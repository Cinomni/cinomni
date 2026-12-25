using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cinomni.Perf;

/// <summary>
/// Counts what each scenario asks of the database. This is a separate pass because logging every command is not free: the Host is
/// started again with the data-access command log switched on, each scenario is called once, and the commands logged while it
/// ran are counted by the request they belong to. Background workers log commands too; those carry no request and are not counted.
/// </summary>
internal static partial class QueryPass
{
    private const string CountDatabase = "cinomni_perf_count";

    private static readonly TimeSpan LogQuiet = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LongestLogWait = TimeSpan.FromSeconds(10);

    public static async Task<JsonObject> RunAsync(
        Options options, string hostDll, HostSettings main, string seedDb, string outFolder, int port, Manifest manifest)
    {
        await using var host = await StartLoggingHostAsync(hostDll, main, seedDb, outFolder, port);
        var logPath = host.LogPath;
        using var admin = await Api.LoginAsync(host.BaseAddress, Defaults.AdminName);
        using var viewer1 = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(1));
        using var viewer3 = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(3));
        var inputs = await Scenarios.DiscoverAsync(viewer1, admin);
        var scenarios = Scenarios.Build(WebClient.From(options), viewer1, viewer3, admin, inputs);

        var results = new JsonArray();
        foreach (var scenario in scenarios)
        {
            await scenario.Call(0);
            results.Add(await CountAsync(logPath, $"{scenario.Name}@{scenario.Actor}", () => scenario.Call(1)));
        }

        // The write paths a viewer exercises all day: opening a session, one progress report, a range of the file, closing it.
        var (session, _) = await PlaybackSession.StartAsync(viewer1, manifest.Asset("direct"));
        if (session is not null)
        {
            results.Add(await CountAsync(logPath, "playback.report-progress@member", async () =>
            {
                var reply = await session.ReportAsync(10_000_000, 900_000_000, 1);
                return new Sample(reply.TotalMs, reply.HeadersMs, reply.Bytes, reply.Status);
            }));
            results.Add(await CountAsync(logPath, "playback.direct-range@member", async () =>
            {
                var reply = (await session.FetchMoreAsync(0))[0];
                return new Sample(reply.TotalMs, reply.HeadersMs, reply.Bytes, reply.Status);
            }));
            await session.StopAsync();
        }

        results.Add(await CountAsync(logPath, "playback.start-direct@member", async () =>
        {
            var (opened, reply) = await PlaybackSession.StartAsync(viewer1, manifest.Asset("direct"));
            if (opened is not null)
            {
                await opened.StopAsync();
            }

            return new Sample(reply.TotalMs, reply.HeadersMs, reply.Bytes, reply.Status);
        }));
        await host.StopAsync();
        return new JsonObject { ["database"] = CountDatabase, ["scenarios"] = results };
    }

    /// <summary>The same count for the pages of the web client alone, by page and account.</summary>
    public static async Task<Dictionary<string, JsonObject>> CountPagesAsync(
        WebClient client, string hostDll, HostSettings main, string seedDb, string outFolder, int port)
    {
        await using var host = await StartLoggingHostAsync(hostDll, main, seedDb, outFolder, port);
        using var admin = await Api.LoginAsync(host.BaseAddress, Defaults.AdminName);
        using var member = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(1));
        var counted = new Dictionary<string, JsonObject>();
        foreach (var (name, actor, call) in client.Pages(member, admin))
        {
            await call(0);
            counted[$"{name}@{actor}"] = await CountAsync(host.LogPath, $"{name}@{actor}", () => call(1));
        }

        return counted;
    }

    private static async Task<HostProcess> StartLoggingHostAsync(string hostDll, HostSettings main, string seedDb, string outFolder, int port)
    {
        await Db.CloneAsync(seedDb, CountDatabase);
        var logPath = Path.Combine(outFolder, "host-queries.log");
        if (File.Exists(logPath))
        {
            File.Delete(logPath);
        }

        var extra = new Dictionary<string, string>
        {
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
            ["Logging:Console:FormatterOptions:IncludeScopes"] = "true",
        };
        var host = new HostProcess(hostDll, new HostSettings(CountDatabase, main.DataRoot), port, logPath, extra);
        await host.StartAsync(TimeSpan.FromMinutes(2));
        return host;
    }

    private static async Task<JsonObject> CountAsync(string logPath, string name, Func<Task<Sample>> call)
    {
        await WaitForTheLogAsync(logPath);
        var from = new FileInfo(logPath).Length;
        var sample = await call();
        await WaitForTheLogAsync(logPath);
        var text = ReadFrom(logPath, from);

        var commands = new List<(string Path, string Request, double Ms)>();
        foreach (var block in Blocks(text))
        {
            if (!block.Contains("Executed DbCommand", StringComparison.Ordinal))
            {
                continue;
            }

            var path = PathPattern().Match(block);
            if (!path.Success)
            {
                continue;
            }

            var ms = ElapsedPattern().Match(block);
            commands.Add((Normalise(path.Groups[1].Value), RequestPattern().Match(block).Groups[1].Value, ms.Success ? double.Parse(ms.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0));
        }

        var byPath = new JsonObject();
        foreach (var group in commands.GroupBy(c => c.Path))
        {
            byPath[group.Key] = group.Count();
        }

        var result = new JsonObject
        {
            ["name"] = name,
            ["status"] = sample.Status,
            ["requests"] = commands.Select(c => c.Request).Distinct().Count(),
            ["commands"] = commands.Count,
            ["commandMsTotal"] = Stats.Round(commands.Sum(c => c.Ms)),
            ["commandsByPath"] = byPath,
        };
        Console.WriteLine($"    {name,-44} {commands.Count,4} commands, {commands.Sum(c => c.Ms),7:F0} ms in the database, status {sample.Status}");
        return result;
    }

    /// <summary>
    /// The Host writes its log behind the work it describes, and further behind on a busy machine: what a request did is
    /// there once the file has stopped growing.
    /// </summary>
    private static async Task WaitForTheLogAsync(string logPath)
    {
        var until = DateTimeOffset.UtcNow + LongestLogWait;
        long seen;
        do
        {
            seen = new FileInfo(logPath).Length;
            await Task.Delay(LogQuiet);
        }
        while (new FileInfo(logPath).Length != seen && DateTimeOffset.UtcNow < until);
    }

    private static string ReadFrom(string path, long offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>A log entry is its first line and the indented lines under it.</summary>
    private static IEnumerable<string> Blocks(string text)
    {
        var current = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }

            current.AppendLine(line);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static string Normalise(string path) => GuidPattern().Replace(path, "{id}");

    [GeneratedRegex(@"RequestPath:(\S+)")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"RequestId:(\S+)")]
    private static partial Regex RequestPattern();

    [GeneratedRegex(@"Executed DbCommand \((\d+)ms\)")]
    private static partial Regex ElapsedPattern();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}
