using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// The pages of the web client alone, each against a Host process of its own: what a page costs in time, in bytes plain
/// and packed, in commands and rows of the database, in processor time and in memory. A run takes a few minutes, so
/// that runs of two builds can be taken in turns on a machine that does other things too.
/// </summary>
internal sealed class PagesRunner(Options options)
{
    private const int Warmup = 5;

    /// <summary>People who open the same page at once, for the memory it takes to answer them.</summary>
    private const int Together = 4;

    /// <summary>The processor time, in cores, below which a Host that nobody asks anything counts as settled.</summary>
    private const double SettledCores = 0.05;

    private readonly WebClient _client = WebClient.From(options);

    private readonly int _samples = options.GetInt("samples", 30);

    public async Task<int> RunAsync()
    {
        var hostDll = Path.GetFullPath(options.Get("host") ?? throw new ArgumentException("--host <Cinomni.Host.dll> is required."));
        var outFolder = Path.GetFullPath(options.Get("out") ?? throw new ArgumentException("--out <folder> is required."));
        var seedDb = options.Get("seed-database", Defaults.SeedDatabase);
        var runDb = options.Get("database", Defaults.RunDatabase);
        var port = options.GetInt("port", 5371);
        Directory.CreateDirectory(outFolder);
        var settings = new HostSettings(runDb, Defaults.DataRoot);
        settings.CreateFolders();
        var manifest = new Manifest(Path.Combine(settings.DataRoot, $"manifest-{seedDb}.json"));

        var result = new JsonObject
        {
            ["label"] = options.Get("label", "pages"),
            ["client"] = _client.Name,
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["environment"] = await Runner.DescribeEnvironmentAsync(hostDll, options),
            ["seed"] = manifest.Raw["counts"]!.DeepClone(),
            ["machineAtStart"] = Runner.Machine(),
        };
        Console.WriteLine($"pages: {result["label"]}, the {_client.Name} client against {hostDll}");
        await Db.CloneAsync(seedDb, runDb);

        var commands = await QueryPass.CountPagesAsync(_client, hostDll, settings, seedDb, outFolder, port + 1);
        var pages = new JsonArray();
        var count = commands.Count;
        for (var index = 0; index < count; index++)
        {
            pages.Add(await MeasureAsync(index, hostDll, settings, runDb, outFolder, port, commands));
        }

        result["pages"] = pages;
        result["machineAtEnd"] = Runner.Machine();
        var path = Path.Combine(outFolder, "pages.json");
        await File.WriteAllTextAsync(path, Json.Write(result));
        Console.WriteLine($"pages: {path}");
        return pages.All(page => page!["errors"]!.GetValue<int>() == 0) ? 0 : 3;
    }

    private async Task<JsonObject> MeasureAsync(
        int index, string hostDll, HostSettings settings, string runDb, string outFolder, int port, Dictionary<string, JsonObject> commands)
    {
        await using var host = new HostProcess(hostDll, settings, port, Path.Combine(outFolder, "host-pages.log"));
        await host.StartAsync(TimeSpan.FromMinutes(2));
        using var admin = await Api.LoginAsync(host.BaseAddress, Defaults.AdminName);
        using var member = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(1));
        var (name, actor, call) = _client.Pages(member, admin)[index];
        var api = actor == "admin" ? admin : member;
        var db = new Db(runDb);
        var measurer = new Measurer(host, db, options);

        for (var i = 0; i < Warmup; i++)
        {
            await call(i);
        }

        var idle = await measurer.MeasureSettledIdleAsync(TimeSpan.FromSeconds(5), SettledCores, TimeSpan.FromSeconds(60));
        var calm = await measurer.Machine.WaitForCalmAsync(
            options.GetInt("calm-cores-tenths", 5) / 10.0, TimeSpan.FromSeconds(options.GetInt("calm-wait-seconds", 60)));

        host.ResetPeakMemory();
        var dbBefore = await db.SettledCountersAsync();
        var machineBefore = measurer.Machine.Read();
        var cpuBefore = host.Read();
        var samples = new List<Sample>(_samples);
        for (var i = 0; i < _samples; i++)
        {
            samples.Add(await call(i));
        }

        var cpuAfter = host.Read();
        var machineAfter = measurer.Machine.Read();
        var dbAfter = await db.SettledCountersAsync();
        var oneByOne = host.Read().PeakRssBytes;

        host.ResetPeakMemory();
        var crowd = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, Together).Select(async person =>
        {
            for (var i = 0; i < _samples / 2; i++)
            {
                await call(person + i);
            }
        }));
        var crowdSeconds = Stopwatch.GetElapsedTime(crowd).TotalSeconds;
        var together = host.Read().PeakRssBytes;

        var delta = dbAfter - dbBefore;
        var cpuSeconds = cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds - idle.CpuSecondsPerSecond * (cpuAfter.At - cpuBefore.At).TotalSeconds;
        var rows = delta.TuplesReturned - idle.ReturnedPerSecond * (dbAfter.At - dbBefore.At).TotalSeconds;
        var counted = commands[$"{name}@{actor}"];
        var page = new JsonObject
        {
            ["name"] = name,
            ["actor"] = actor,
            ["n"] = samples.Count,
            ["ms"] = Stats.Summarise(samples.Select(sample => sample.Ms).ToList()),
            ["bytes"] = Stats.Median(samples.Select(sample => (double)sample.Bytes).ToList()),
            ["bytesGzip"] = await PackedAsync(api, call, "gzip"),
            ["bytesBrotli"] = await PackedAsync(api, call, "br"),
            ["requests"] = counted["requests"]!.DeepClone(),
            ["commands"] = counted["commands"]!.DeepClone(),
            ["commandsByPath"] = counted["commandsByPath"]!.DeepClone(),
            ["rowsRead"] = Stats.Round(Math.Max(0, rows) / samples.Count),
            ["hostCpuMs"] = Stats.Round(Math.Max(0, cpuSeconds) * 1000 / samples.Count),
            ["peakRssMb"] = Stats.Round(oneByOne / 1048576.0),
            ["peakRssMbTogether"] = Stats.Round(together / 1048576.0),
            ["pagesPerSecondTogether"] = Stats.Round(Together * (_samples / 2) / crowdSeconds),
            ["errors"] = samples.Count(sample => sample.Status != 200),
            ["otherProcessesCores"] = Stats.Round(MachineReading.OtherCores(machineBefore, machineAfter)),
            ["idleCores"] = Stats.Round(idle.CpuSecondsPerSecond),
            ["idleRowsPerSecond"] = Stats.Round(idle.ReturnedPerSecond),
            ["waitedForQuietSeconds"] = Stats.Round(calm.WaitedSeconds),
        };
        Console.WriteLine(
            $"  {name,-14} {actor,-6} median {page["ms"]!["median"],7} ms  p95 {page["ms"]!["p95"],7} ms  {(long)page["bytes"]!.GetValue<double>(),10:N0} B  "
            + $"gzip {(long)page["bytesGzip"]!.GetValue<double>(),9:N0} B  {page["commands"],3} commands  {page["rowsRead"],9} rows  cpu {page["hostCpuMs"],7} ms  "
            + $"peak {page["peakRssMb"]}/{page["peakRssMbTogether"]} MB  errors {page["errors"]}  others {page["otherProcessesCores"]} cores");
        await host.StopAsync();
        return page;
    }

    private async Task<double> PackedAsync(Api api, Func<int, Task<Sample>> call, string encoding)
    {
        api.AcceptEncoding = encoding;
        var sizes = new List<double>(_samples);
        for (var i = 0; i < _samples; i++)
        {
            sizes.Add((await call(i)).Bytes);
        }

        api.AcceptEncoding = null;
        return Stats.Median(sizes);
    }
}
