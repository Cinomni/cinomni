using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>One timed call: how long it took, how long to the first byte, how big the answer was, and how it ended.</summary>
internal readonly record struct Sample(double Ms, double HeadersMs, long Bytes, int Status);

/// <summary>What the Host did while nothing was asked of it: the floor every scenario's counters are measured above.</summary>
internal sealed record IdleRate(double CpuSecondsPerSecond, double TransactionsPerSecond, double ReturnedPerSecond, double FetchedPerSecond, double WrittenPerSecond, double BlocksPerSecond);

/// <summary>
/// What the whole machine was doing at an instant, split into the Host and its children, the database server of the run, and
/// everything else. The machine is shared with other work the tool cannot stop, so every sample carries how much of it was not ours.
/// </summary>
internal sealed record MachineReading(DateTimeOffset At, double BusySeconds, double HostSeconds, double DatabaseSeconds)
{
    /// <summary>The average number of cores that other processes used between two readings.</summary>
    public static double OtherCores(MachineReading before, MachineReading after)
    {
        var seconds = (after.At - before.At).TotalSeconds;
        if (seconds <= 0)
        {
            return 0;
        }

        var other = (after.BusySeconds - before.BusySeconds) - (after.HostSeconds - before.HostSeconds) - (after.DatabaseSeconds - before.DatabaseSeconds);
        return Math.Max(0, other / seconds);
    }
}

/// <summary>Reads the machine's busy time from /proc/stat and the database server's own from its processes.</summary>
internal sealed class MachineMeter(HostProcess host)
{
    private readonly int? _database = DatabasePid(Defaults.Port);
    private readonly HashSet<int> _allowed = AllowedCpus();

    public MachineReading Read()
    {
        // Only the processors this tool may run on count: work on others cannot take time from it.
        var busy = 0.0;
        foreach (var line in File.ReadLines("/proc/stat").Where(l => l.StartsWith("cpu", StringComparison.Ordinal) && l.Length > 3 && char.IsDigit(l[3])))
        {
            var cpu = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!_allowed.Contains(int.Parse(cpu[0][3..], System.Globalization.CultureInfo.InvariantCulture)))
            {
                continue;
            }

            // user nice system idle iowait irq softirq steal: idle and iowait are the machine waiting, the rest is work or work lost.
            double Jiffies(int index) => double.Parse(cpu[index], System.Globalization.CultureInfo.InvariantCulture);
            busy += (Jiffies(1) + Jiffies(2) + Jiffies(3) + Jiffies(6) + Jiffies(7) + Jiffies(8)) / 100.0;
        }

        var database = 0.0;
        if (_database is { } pid)
        {
            foreach (var process in HostProcess.DescendantsOf(pid).Select(d => d.Pid).Append(pid))
            {
                try
                {
                    var reading = HostProcess.ReadPid(process);
                    database += reading.CpuSeconds;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
                {
                    // It ended between the listing and the reading.
                }
            }

            database += HostProcess.FinishedChildrenSecondsOf(pid);
        }

        return new MachineReading(DateTimeOffset.UtcNow, busy, host.Read().TreeCpuSeconds, database);
    }

    /// <summary>The processors this process may run on, from its own status (for example "0-3" or "0,2-5").</summary>
    private static HashSet<int> AllowedCpus()
    {
        var line = File.ReadLines("/proc/self/status").First(l => l.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal));
        var allowed = new HashSet<int>();
        foreach (var part in line.Split(':')[1].Trim().Split(','))
        {
            var range = part.Split('-');
            var first = int.Parse(range[0], System.Globalization.CultureInfo.InvariantCulture);
            var last = int.Parse(range[^1], System.Globalization.CultureInfo.InvariantCulture);
            for (var cpu = first; cpu <= last; cpu++)
            {
                allowed.Add(cpu);
            }
        }

        return allowed;
    }

    /// <summary>
    /// Waits until other processes use no more than the given number of cores, for at most the given time, and says how long it
    /// waited and what it last saw. The machine is shared with work the tool cannot stop, so a quiet moment is waited for, not assumed.
    /// </summary>
    public async Task<(double WaitedSeconds, double OtherCores)> WaitForCalmAsync(double cores, TimeSpan longest)
    {
        var started = DateTimeOffset.UtcNow;
        while (true)
        {
            var before = Read();
            await Task.Delay(TimeSpan.FromSeconds(4));
            var seen = MachineReading.OtherCores(before, Read());
            var waited = DateTimeOffset.UtcNow - started;
            if (seen <= cores || waited >= longest)
            {
                return (waited.TotalSeconds, seen);
            }
        }
    }

    /// <summary>The server that listens on the port: the one process named postgres whose command line gives that port and whose parent is not one.</summary>
    private static int? DatabasePid(int port)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            try
            {
                var command = File.ReadAllText($"{directory}/cmdline").Replace('\0', ' ');
                if (command.Contains("postgres", StringComparison.Ordinal) && command.Contains($"-p {port}", StringComparison.Ordinal)
                    && !command.Contains("postgres:", StringComparison.Ordinal))
                {
                    return int.Parse(System.IO.Path.GetFileName(directory), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
            {
                // The process ended while it was being read.
            }
        }

        return null;
    }
}

/// <summary>What one scenario has gathered over the passes of a run.</summary>
internal sealed class Gathered(string group, string name, string actor, int samples, Func<int, Task<Sample>> call)
{
    public string Group { get; } = group;

    public string Name { get; } = name;

    public string Actor { get; } = actor;

    public int Samples { get; } = samples;

    public Func<int, Task<Sample>> Call { get; } = call;

    public List<Sample> Measured { get; } = [];

    public List<double> PassMedians { get; } = [];

    public List<double> OtherCores { get; } = [];

    public double Seconds { get; set; }

    public double HostCpuSeconds { get; set; }

    public double CallSeconds { get; set; }

    public DbCounters Delta { get; set; }
}

/// <summary>
/// Runs every scenario in several passes, so a burst of other work on the machine falls on a slice of each scenario's sample and not
/// on one scenario entirely. Calls that are not counted come first; then each scenario's share of its sample, one call at a time. The
/// Host's CPU and the database's own counters are read around each share and the idle rate is taken off, so what is left is the call.
/// </summary>
internal sealed class Measurer(HostProcess host, Db db, Options options)
{
    private readonly int _warmup = options.GetInt("warmup", 3);

    private readonly double _scale = options.Has("quick") ? 0.2 : 1.0;

    private readonly MachineMeter _machine = new(host);

    public int Passes { get; } = options.GetInt("passes", options.Has("quick") ? 2 : 3);

    public IdleRate? Idle { get; set; }

    public JsonArray Results { get; } = [];

    public JsonArray Calm { get; } = [];

    public MachineMeter Machine => _machine;

    public int Samples(int n) => Math.Max(5, (int)Math.Round(n * _scale));

    public async Task<IdleRate> MeasureIdleAsync(TimeSpan window)
    {
        var cpuBefore = host.Read();
        var before = await db.SettledCountersAsync();
        await Task.Delay(window);
        var after = await db.SettledCountersAsync();
        var cpuAfter = host.Read();
        var seconds = (after.At - before.At).TotalSeconds;
        var delta = after - before;
        return Idle = new IdleRate(
            (cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds) / (cpuAfter.At - cpuBefore.At).TotalSeconds,
            delta.Transactions / seconds,
            delta.TuplesReturned / seconds,
            delta.TuplesFetched / seconds,
            delta.TuplesWritten / seconds,
            (delta.BlocksHit + delta.BlocksRead) / seconds);
    }

    /// <summary>
    /// The same floor, taken once the Host has finished what it does after starting: a floor taken in the middle of that work is
    /// larger than what a page costs and would hide it. After the longest wait the last reading is used as it is.
    /// </summary>
    public async Task<IdleRate> MeasureSettledIdleAsync(TimeSpan window, double cores, TimeSpan longest)
    {
        var started = DateTimeOffset.UtcNow;
        var idle = await MeasureIdleAsync(window);
        while (idle.CpuSecondsPerSecond > cores && DateTimeOffset.UtcNow - started < longest)
        {
            idle = await MeasureIdleAsync(window);
        }

        return idle;
    }

    /// <summary>Runs all scenarios, pass after pass, and returns one result for each.</summary>
    public async Task<JsonArray> RunAllAsync(IEnumerable<ReadScenario> scenarios)
    {
        var all = scenarios.Select(s => new Gathered(s.Group, s.Name, s.Actor, Samples(s.Samples), s.Call)).ToList();
        for (var pass = 1; pass <= Passes; pass++)
        {
            var calm = await _machine.WaitForCalmAsync(options.GetInt("calm-cores-tenths", 5) / 10.0, TimeSpan.FromSeconds(options.GetInt("calm-wait-seconds", 90)));
            Calm.Add(new JsonObject { ["pass"] = pass, ["waitedSeconds"] = Stats.Round(calm.WaitedSeconds), ["otherCoresThen"] = Stats.Round(calm.OtherCores) });
            Console.WriteLine($"  pass {pass} of {Passes} (waited {calm.WaitedSeconds:F0} s for a quiet machine, others then {calm.OtherCores:F1} cores)");
            foreach (var scenario in all)
            {
                var share = (int)Math.Ceiling(scenario.Samples / (double)Passes);
                await SampleAsync(scenario, share, pass == 1 ? _warmup : 1);
            }
        }

        var results = new JsonArray();
        foreach (var scenario in all)
        {
            results.Add(Finish(scenario));
        }

        return results;
    }

    private async Task SampleAsync(Gathered scenario, int count, int warmup)
    {
        for (var i = 0; i < warmup; i++)
        {
            await scenario.Call(-1 - i);
        }

        var dbBefore = await db.SettledCountersAsync();
        var machineBefore = _machine.Read();
        var cpuBefore = host.Read();
        var share = new List<Sample>(count);
        for (var i = 0; i < count; i++)
        {
            share.Add(await scenario.Call(scenario.Measured.Count + i));
        }

        // The Host's CPU and the machine's are read the moment the calls end, so the settling wait is not in them.
        var cpuAfter = host.Read();
        var machineAfter = _machine.Read();
        var dbAfter = await db.SettledCountersAsync();
        scenario.Measured.AddRange(share);
        scenario.PassMedians.Add(Stats.Median(share.Select(s => s.Ms).ToList()));
        scenario.OtherCores.Add(MachineReading.OtherCores(machineBefore, machineAfter));
        scenario.Seconds += (dbAfter.At - dbBefore.At).TotalSeconds;
        scenario.HostCpuSeconds += cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds;
        scenario.CallSeconds += (cpuAfter.At - cpuBefore.At).TotalSeconds;
        scenario.Delta += dbAfter - dbBefore;
    }

    private JsonObject Finish(Gathered scenario)
    {
        var count = scenario.Measured.Count;
        var idle = Idle ?? new IdleRate(0, 0, 0, 0, 0, 0);
        var seconds = scenario.Seconds;
        var delta = scenario.Delta;

        double PerCall(double total, double rate) => Math.Max(0, total - rate * seconds) / count;

        var result = new JsonObject
        {
            ["group"] = scenario.Group,
            ["name"] = scenario.Name,
            ["actor"] = scenario.Actor,
            ["n"] = count,
            ["passes"] = Passes,
            ["warmup"] = _warmup,
            ["ms"] = Stats.Summarise(scenario.Measured.Select(s => s.Ms).ToList()),
            ["passMedianMs"] = new JsonArray(scenario.PassMedians.Select(m => (JsonNode)Stats.Round(m)).ToArray()),
            ["firstByteMs"] = Stats.Summarise(scenario.Measured.Select(s => s.HeadersMs).ToList()),
            ["bytes"] = Stats.Summarise(scenario.Measured.Select(s => (double)s.Bytes).ToList()),
            ["errors"] = scenario.Measured.Count(s => s.Status is < 200 or >= 300),
            ["statuses"] = new JsonObject(scenario.Measured.GroupBy(s => s.Status.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count()))),
            ["db"] = new JsonObject
            {
                ["transactionsPerCall"] = Stats.Round(PerCall(delta.Transactions, idle.TransactionsPerSecond)),
                ["rowsReturnedPerCall"] = Stats.Round(PerCall(delta.TuplesReturned, idle.ReturnedPerSecond)),
                ["rowsFetchedPerCall"] = Stats.Round(PerCall(delta.TuplesFetched, idle.FetchedPerSecond)),
                ["rowsWrittenPerCall"] = Stats.Round(PerCall(delta.TuplesWritten, idle.WrittenPerSecond)),
                ["buffersPerCall"] = Stats.Round(PerCall(delta.BlocksHit + delta.BlocksRead, idle.BlocksPerSecond)),
            },
            ["hostCpuMsPerCall"] = Stats.Round(Math.Max(0, scenario.HostCpuSeconds - idle.CpuSecondsPerSecond * scenario.CallSeconds) * 1000 / count),
            ["otherProcessesCores"] = Stats.Summarise(scenario.OtherCores),
        };
        Console.WriteLine(
            $"  {scenario.Name,-40} {scenario.Actor,-8} n={count,3}  median {result["ms"]!["median"],8} ms  min {result["ms"]!["min"],8}  p95 {result["ms"]!["p95"],8} ms  "
            + $"{(long)(double)result["bytes"]!["median"]!,10:N0} B  errors {result["errors"]}  others {result["otherProcessesCores"]!["median"]} cores");
        return result;
    }

    public static Func<int, Task<Sample>> Get(Api api, Func<int, string> path) => async index =>
    {
        var reply = await api.GetAsync(path(index));
        return new Sample(reply.TotalMs, reply.HeadersMs, reply.Bytes, reply.Status);
    };

    /// <summary>Requests a page makes together, started at once as a browser does; the time is until the last answer is in.</summary>
    public static Func<int, Task<Sample>> Together(Api api, Func<int, string[]> paths) => async index =>
    {
        var start = Stopwatch.GetTimestamp();
        var replies = await Task.WhenAll(paths(index).Select(path => api.GetAsync(path)));
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var status = replies.FirstOrDefault(r => !r.Ok)?.Status ?? 200;
        return new Sample(elapsed, replies.Max(r => r.HeadersMs), replies.Sum(r => r.Bytes), status);
    };
}

/// <summary>Reads CPU, memory, connections and children of the Host once a second while something else runs, and keeps the extremes.</summary>
internal sealed class Watcher : IAsyncDisposable
{
    private readonly HostProcess _host;
    private readonly Db _db;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ProcessReading _first;
    private readonly MachineMeter _meter;
    private readonly MachineReading _machineFirst;
    private ProcessReading _last;

    public Watcher(HostProcess host, Db db)
    {
        _host = host;
        _db = db;
        _meter = new MachineMeter(host);
        _machineFirst = _meter.Read();
        _first = _last = host.Read();
        _loop = Task.Run(LoopAsync);
    }

    public long PeakRssBytes { get; private set; }

    public int MaxConnections { get; private set; }

    public int MaxEncoders { get; private set; }

    public int MaxThreads { get; private set; }

    private async Task LoopAsync()
    {
        var tick = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _last = _host.Read();
                PeakRssBytes = Math.Max(PeakRssBytes, _last.RssBytes);
                MaxThreads = Math.Max(MaxThreads, _last.Threads);
                MaxEncoders = Math.Max(
                    MaxEncoders,
                    _host.Descendants().Count(d => d.Name.StartsWith("ffmpeg", StringComparison.Ordinal) || d.Name.StartsWith("ffprobe", StringComparison.Ordinal)));
                if (tick++ % 2 == 0)
                {
                    MaxConnections = Math.Max(MaxConnections, await _db.ConnectionsAsync());
                }

                await Task.Delay(500, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or Npgsql.NpgsqlException)
            {
                await Task.Delay(500);
            }
        }
    }

    public async Task<JsonObject> StopAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        var wall = (_last.At - _first.At).TotalSeconds;
        var others = MachineReading.OtherCores(_machineFirst, _meter.Read());
        return new JsonObject
        {
            ["otherProcessesCores"] = Stats.Round(others),
            ["windowSeconds"] = Stats.Round(wall),
            ["hostCpuPercentOfOneCore"] = Stats.Round(wall > 0 ? (_last.TreeCpuSeconds - _first.TreeCpuSeconds) / wall * 100 : 0),
            ["peakRssMb"] = Stats.Round(PeakRssBytes / 1048576.0),
            ["maxThreads"] = MaxThreads,
            ["maxDbConnections"] = MaxConnections,
            ["maxFfmpegOrFfprobe"] = MaxEncoders,
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
