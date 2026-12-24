using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>The ids the seed wrote down, so a run needs no search to find the files that can really be played.</summary>
internal sealed class Manifest
{
    private readonly JsonNode _root;

    public Manifest(string path) => _root = JsonNode.Parse(File.ReadAllText(path))!;

    public string Asset(string kind) => _root["playable"]![kind]!["assetId"]!.GetValue<string>();

    public string Work(string kind) => _root["playable"]![kind]!["workId"]!.GetValue<string>();

    public string Anchor => _root["anchor"]!.GetValue<string>();

    public JsonNode Counts => _root["counts"]!;

    public JsonNode Raw => _root;
}

/// <summary>
/// Household load: viewers who have a session open and report where they are, while the server does its other work.
/// A viewer's progress is reported on a faster beat than the web client's ten seconds so that a short window holds enough
/// reports to measure; the cost of one report does not depend on the beat, and the result states how many there were.
/// </summary>
internal sealed class Load(HostProcess host, Db db, Manifest manifest, Options options)
{
    private readonly TimeSpan _beat = TimeSpan.FromSeconds(options.GetInt("progress-seconds", 2));

    public async Task<JsonObject> ViewersAsync(
        string name, IReadOnlyList<(Api Api, string Kind)> viewers, TimeSpan window, Func<Task<JsonObject>>? alongside = null,
        Func<int, Task<Sample>>? openHome = null)
    {
        Console.WriteLine($"  load {name}: {string.Join(", ", viewers.Select(v => v.Kind))} for {window.TotalSeconds:F0}s{(alongside is null ? string.Empty : " with a library scan")}");
        var calm = await new MachineMeter(host).WaitForCalmAsync(options.GetInt("calm-cores-tenths", 5) / 10.0, TimeSpan.FromSeconds(options.GetInt("calm-wait-seconds", 90)));
        var outboxBefore = await db.OutboxTotalAsync();
        var dbBefore = await db.SettledCountersAsync();
        await using var watcher = new Watcher(host, db);

        var progressMs = new List<double>();
        var serveMs = new List<double>();
        var startMs = new List<double>();
        var firstMediaMs = new List<double>();
        var homeMs = new List<double>();
        var failures = new List<string>();
        var reports = 0;
        var errors = 0;
        var gate = new object();

        var scanTask = alongside is null ? null : Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            return await alongside();
        });

        var started = Stopwatch.GetTimestamp();
        var tasks = viewers.Select(async viewer =>
        {
            var (session, reply) = await PlaybackSession.StartAsync(viewer.Api, manifest.Asset(viewer.Kind));
            if (session is null)
            {
                lock (gate)
                {
                    failures.Add($"{viewer.Kind}: start answered {reply.Status} {reply.Text()}");
                }

                return;
            }

            var (first, failure) = await session.FirstMediaAsync(TimeSpan.FromSeconds(60));
            lock (gate)
            {
                startMs.Add(session.RequestMs);
                firstMediaMs.Add(first);
                if (failure is not null)
                {
                    failures.Add($"{viewer.Kind}: {failure}");
                }
            }

            var begin = Stopwatch.GetTimestamp();
            var duration = (long)(90 * TimeSpan.TicksPerSecond);
            var sequence = 0;
            var offset = 0L;
            var progressLoop = Task.Run(async () =>
            {
                while (Stopwatch.GetElapsedTime(begin) < window)
                {
                    await Task.Delay(_beat);
                    var position = (long)(Stopwatch.GetElapsedTime(begin).TotalSeconds * TimeSpan.TicksPerSecond);
                    var report = await session.ReportAsync(Math.Min(position, duration - 1), duration, ++sequence);
                    lock (gate)
                    {
                        reports++;
                        progressMs.Add(report.TotalMs);
                        errors += report.Ok ? 0 : 1;
                    }
                }
            });
            var serveLoop = Task.Run(async () =>
            {
                while (Stopwatch.GetElapsedTime(begin) < window)
                {
                    foreach (var piece in await session.FetchMoreAsync(offset))
                    {
                        lock (gate)
                        {
                            serveMs.Add(piece.TotalMs);
                            errors += piece.Status is 200 or 206 ? 0 : 1;
                        }
                    }

                    offset = (offset + 262_144) % 700_000;
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            });
            await Task.WhenAll(progressLoop, serveLoop);
            await session.StopAsync();
        }).ToList();

        // Somebody else opening Home every other second while the rest watch, so a page that is dear to answer shows here.
        if (openHome is not null)
        {
            tasks.Add(Task.Run(async () =>
            {
                for (var visit = 0; Stopwatch.GetElapsedTime(started) < window; visit++)
                {
                    var sample = await openHome(visit);
                    lock (gate)
                    {
                        homeMs.Add(sample.Ms);
                        errors += sample.Status is 200 ? 0 : 1;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }));
        }

        await Task.WhenAll(tasks);
        JsonObject? scan = null;
        if (scanTask is not null)
        {
            scan = await scanTask;
        }

        var wall = Stopwatch.GetElapsedTime(started);
        var resources = await watcher.StopAsync();
        await Task.Delay(TimeSpan.FromSeconds(4));
        var dbAfter = await db.SettledCountersAsync();
        var outboxAfter = await db.OutboxTotalAsync();
        var delta = dbAfter - dbBefore;
        var seconds = (dbAfter.At - dbBefore.At).TotalSeconds;

        var result = new JsonObject
        {
            ["name"] = name,
            ["viewers"] = new JsonArray(viewers.Select(v => (JsonNode)v.Kind).ToArray()),
            ["windowSeconds"] = Stats.Round(wall.TotalSeconds),
            ["waitedForQuietSeconds"] = Stats.Round(calm.WaitedSeconds),
            ["progressBeatSeconds"] = _beat.TotalSeconds,
            ["startRequestMs"] = Stats.Summarise(startMs),
            ["firstMediaMs"] = Stats.Summarise(firstMediaMs),
            ["progressReportMs"] = Stats.Summarise(progressMs),
            ["serveMs"] = Stats.Summarise(serveMs),
            ["homeMs"] = Stats.Summarise(homeMs),
            ["reports"] = reports,
            ["errors"] = errors,
            ["failures"] = new JsonArray(failures.Select(f => (JsonNode)f).ToArray()),
            ["resources"] = resources,
            ["outbox"] = new JsonObject
            {
                ["rowsAdded"] = outboxAfter - outboxBefore,
                ["rowsPerProgressReport"] = reports == 0 ? 0 : Stats.Round((double)(outboxAfter - outboxBefore) / reports),
            },
            ["db"] = new JsonObject
            {
                ["transactionsPerSecond"] = Stats.Round(delta.Transactions / seconds),
                ["rowsReturnedPerSecond"] = Stats.Round(delta.TuplesReturned / seconds),
                ["rowsWrittenPerSecond"] = Stats.Round(delta.TuplesWritten / seconds),
            },
        };
        if (scan is not null)
        {
            result["scan"] = scan;
        }

        Console.WriteLine(
            $"    first media {result["firstMediaMs"]!["median"]} ms, progress report median {result["progressReportMs"]!["median"]} ms (p95 {result["progressReportMs"]!["p95"]}), "
            + $"cpu {resources["hostCpuPercentOfOneCore"]}% of a core, peak rss {resources["peakRssMb"]} MB, connections {resources["maxDbConnections"]}, errors {errors}");
        return result;
    }

    /// <summary>Adds a folder as a library root and scans it; returns how the scan went, from the administrator's side.</summary>
    public static async Task<JsonObject> ScanAsync(Api admin, HostProcess host, string name, string path)
    {
        var cpuBefore = host.Read();
        var add = await admin.PostAsync("/api/imports/library/roots", new JsonObject { ["name"] = name, ["path"] = path, ["autoAdopt"] = false });
        if (!add.Ok)
        {
            return new JsonObject { ["error"] = $"add root answered {add.Status}: {add.Text()}" };
        }

        var rootId = add.Json()!["id"]!.GetValue<string>();
        var started = Stopwatch.GetTimestamp();
        var request = await admin.PostAsync($"/api/imports/library/roots/{rootId}/scans");
        if (!request.Ok)
        {
            return new JsonObject { ["error"] = $"scan answered {request.Status}: {request.Text()}" };
        }

        var scanId = request.Json()!["id"]!.GetValue<string>();
        JsonNode? last = null;
        var maxEncoders = 0;
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(15))
        {
            var poll = await admin.GetAsync($"/api/imports/library/scans/{scanId}");
            last = poll.Json();
            maxEncoders = Math.Max(maxEncoders, host.Descendants().Count(d => d.Name.StartsWith("ffprobe", StringComparison.Ordinal)));
            if (last?["state"]?.GetValue<string>() is "Completed" or "Failed" or "Cancelled")
            {
                break;
            }

            await Task.Delay(200);
        }

        var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var cpuAfter = host.Read();
        var seen = last?["seen"]?.GetValue<int>() ?? 0;
        return new JsonObject
        {
            ["rootName"] = name,
            ["state"] = last?["state"]?.GetValue<string>(),
            ["seconds"] = Stats.Round(seconds),
            ["filesSeen"] = seen,
            ["filesPerSecond"] = Stats.Round(seconds > 0 ? seen / seconds : 0),
            ["added"] = last?["added"]?.GetValue<int>(),
            ["unchanged"] = last?["unchanged"]?.GetValue<int>(),
            ["failed"] = last?["failed"]?.GetValue<int>(),
            ["needsReview"] = last?["needsReview"]?.GetValue<int>(),
            ["matched"] = last?["matched"]?.GetValue<int>(),
            ["reason"] = last?["reason"]?.GetValue<string>(),
            ["maxConcurrentFfprobe"] = maxEncoders,
            ["hostTreeCpuSeconds"] = Stats.Round(cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds),
        };
    }

    /// <summary>Makes the folders the scans read, once: a thousand files each, every one its own, old enough to count as settled.</summary>
    public static void PrepareScanFolders(HostSettings settings, int files)
    {
        var tiny = Fixtures.PathOf(Fixtures.TinyName);
        foreach (var folder in new[] { "a", "b" })
        {
            var root = Path.Combine(settings.ScanRoot, folder);
            Directory.CreateDirectory(root);
            var present = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f).Length).ToList();
            if (present.Count == files && present.All(length => length > 50L * 1024 * 1024))
            {
                continue;
            }

            Directory.Delete(root, recursive: true);
            Directory.CreateDirectory(root);

            for (var i = 1; i <= files; i++)
            {
                var year = 1980 + i % 40;
                var title = $"Scan Film {(folder == "a" ? "A" : "B")}{i:D4} ({year})";
                var path = Path.Combine(root, $"{title}", $"{title}.mp4");
                Fixtures.WriteVariant(tiny, path, i + (folder == "a" ? 0 : 10_000));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            }
        }
    }
}
