using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>One timed call: how long it took, how long to the first byte, how big the answer was, and how it ended.</summary>
internal readonly record struct Sample(double Ms, double HeadersMs, long Bytes, int Status);

/// <summary>What the Host did while nothing was asked of it: the floor every scenario's counters are measured above.</summary>
internal sealed record IdleRate(double CpuSecondsPerSecond, double TransactionsPerSecond, double ReturnedPerSecond, double FetchedPerSecond, double WrittenPerSecond, double BlocksPerSecond);

/// <summary>
/// Runs a scenario the same way every time: calls that are not counted first, then the sample, one at a time; the Host's CPU
/// and the database's own counters are read around the sample and the idle rate is taken off, so what is left is the call.
/// </summary>
internal sealed class Measurer(HostProcess host, Db db, Options options)
{
    private readonly int _warmup = options.GetInt("warmup", 3);

    private readonly double _scale = options.Has("quick") ? 0.2 : 1.0;

    public IdleRate? Idle { get; set; }

    public JsonArray Results { get; } = [];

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

    public async Task<JsonObject> RunAsync(string group, string name, string actor, int samples, Func<int, Task<Sample>> call, string? note = null)
    {
        var count = Samples(samples);
        for (var i = 0; i < _warmup; i++)
        {
            await call(-1 - i);
        }

        var cpuBefore = host.Read();
        var dbBefore = await db.SettledCountersAsync();
        var measured = new List<Sample>(count);
        for (var i = 0; i < count; i++)
        {
            measured.Add(await call(i));
        }

        var dbAfter = await db.SettledCountersAsync();
        var cpuAfter = host.Read();
        var seconds = (dbAfter.At - dbBefore.At).TotalSeconds;
        var delta = dbAfter - dbBefore;
        var idle = Idle ?? new IdleRate(0, 0, 0, 0, 0, 0);

        double PerCall(double total, double rate) => Math.Max(0, total - rate * seconds) / count;

        var result = new JsonObject
        {
            ["group"] = group,
            ["name"] = name,
            ["actor"] = actor,
            ["n"] = count,
            ["warmup"] = _warmup,
            ["ms"] = Stats.Summarise(measured.Select(s => s.Ms).ToList()),
            ["firstByteMs"] = Stats.Summarise(measured.Select(s => s.HeadersMs).ToList()),
            ["bytes"] = Stats.Summarise(measured.Select(s => (double)s.Bytes).ToList()),
            ["errors"] = measured.Count(s => s.Status is < 200 or >= 300),
            ["statuses"] = new JsonObject(measured.GroupBy(s => s.Status.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count()))),
            ["db"] = new JsonObject
            {
                ["transactionsPerCall"] = Stats.Round(PerCall(delta.Transactions, idle.TransactionsPerSecond)),
                ["rowsReturnedPerCall"] = Stats.Round(PerCall(delta.TuplesReturned, idle.ReturnedPerSecond)),
                ["rowsFetchedPerCall"] = Stats.Round(PerCall(delta.TuplesFetched, idle.FetchedPerSecond)),
                ["rowsWrittenPerCall"] = Stats.Round(PerCall(delta.TuplesWritten, idle.WrittenPerSecond)),
                ["buffersPerCall"] = Stats.Round(PerCall(delta.BlocksHit + delta.BlocksRead, idle.BlocksPerSecond)),
            },
            ["hostCpuMsPerCall"] = Stats.Round(Math.Max(0, cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds - idle.CpuSecondsPerSecond * seconds) * 1000 / count),
        };
        if (note is not null)
        {
            result["note"] = note;
        }

        Results.Add(result);
        Console.WriteLine(
            $"  {name,-44} {actor,-8} n={count,3}  median {result["ms"]!["median"],9} ms  p95 {result["ms"]!["p95"],9} ms  "
            + $"{(long)(double)result["bytes"]!["median"]!,10:N0} B  errors {result["errors"]}");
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
    private ProcessReading _last;

    public Watcher(HostProcess host, Db db)
    {
        _host = host;
        _db = db;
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
        return new JsonObject
        {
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
