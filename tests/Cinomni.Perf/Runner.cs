using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// One complete measurement of a Host build: a clone of the seeded database, the Host as its own process, the fixed
/// scenarios in a fixed order, a separate pass that counts queries, and the checks that nothing is left behind.
/// </summary>
internal sealed class Runner(Options options)
{
    private readonly bool _quick = options.Has("quick");

    public async Task<int> RunAsync()
    {
        var hostDll = Path.GetFullPath(options.Get("host") ?? throw new ArgumentException("--host <Cinomni.Host.dll> is required."));
        var outFolder = Path.GetFullPath(options.Get("out") ?? throw new ArgumentException("--out <folder> is required."));
        var seedDb = options.Get("seed-database", Defaults.SeedDatabase);
        var runDb = options.Get("database", Defaults.RunDatabase);
        var port = options.GetInt("port", 5371);
        var client = WebClient.From(options);
        Directory.CreateDirectory(outFolder);

        var settings = new HostSettings(runDb, Defaults.DataRoot);
        settings.CreateFolders();
        var manifest = new Manifest(Path.Combine(settings.DataRoot, $"manifest-{seedDb}.json"));
        await Fixtures.EnsureAsync();
        Load.PrepareScanFolders(settings, _quick ? 100 : 1000);

        var result = new JsonObject
        {
            ["label"] = options.Get("label", "run"),
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["quick"] = _quick,
            ["client"] = client.Name,
            ["environment"] = await DescribeEnvironmentAsync(hostDll, options),
            ["seed"] = manifest.Raw["counts"]!.DeepClone(),
            ["machineAtStart"] = Machine(),
        };
        var watch = Stopwatch.StartNew();

        Console.WriteLine($"run: {result["label"]} against {hostDll}");
        WipeFolder(settings.TranscodeRoot);
        await Db.CloneAsync(seedDb, runDb);
        var db = new Db(runDb);

        // Cold start: a fresh process each time, timed from launch to a ready answer. The first start of a clone also reads
        // every page of the database from disk, so it is reported on its own and left out of the sample.
        var starts = new List<double>();
        double firstStart = 0;
        var coldRuns = options.GetInt("cold-starts", _quick ? 2 : 6);
        for (var i = 0; i < coldRuns; i++)
        {
            await using var cold = new HostProcess(hostDll, settings, port, Path.Combine(outFolder, "host-cold.log"));
            var took = (await cold.StartAsync(TimeSpan.FromMinutes(2))).TotalMilliseconds;
            if (i == 0)
            {
                firstStart = took;
            }
            else
            {
                starts.Add(took);
            }

            Console.WriteLine($"  cold start {i + 1}: {took:F0} ms");
            await cold.StopAsync();
        }

        result["coldStartToReadyMs"] = new JsonObject { ["first"] = Stats.Round(firstStart), ["sample"] = Stats.Summarise(starts) };

        await using var host = new HostProcess(hostDll, settings, port, Path.Combine(outFolder, "host.log"));
        await host.StartAsync(TimeSpan.FromMinutes(2));
        using var admin = await Api.LoginAsync(host.BaseAddress, Defaults.AdminName);
        using var viewer1 = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(1));
        using var viewer2 = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(2));
        using var viewer3 = await Api.LoginAsync(host.BaseAddress, Defaults.ViewerName(3));

        var all = await admin.GetAsync("/api/catalog/works");
        var visible = all.Json() is JsonArray list ? list.Count : -1;
        Console.WriteLine($"  the administrator sees {visible} works");
        result["worksVisibleToAdministrator"] = visible;

        var idleConnections = await db.ConnectionsAsync();
        var measurer = new Measurer(host, db, options);
        Console.WriteLine("  idle baseline");
        var idle = await measurer.MeasureIdleAsync(TimeSpan.FromSeconds(_quick ? 8 : 20));
        result["idle"] = new JsonObject
        {
            ["hostCpuPercentOfOneCore"] = Stats.Round(idle.CpuSecondsPerSecond * 100),
            ["transactionsPerSecond"] = Stats.Round(idle.TransactionsPerSecond),
            ["rowsReturnedPerSecond"] = Stats.Round(idle.ReturnedPerSecond),
            ["rowsWrittenPerSecond"] = Stats.Round(idle.WrittenPerSecond),
            ["dbConnections"] = idleConnections,
            ["rssMb"] = Stats.Round(host.Read().RssBytes / 1048576.0),
        };

        var inputs = await Scenarios.DiscoverAsync(viewer1, admin);
        var reads = Scenarios.Build(client, viewer1, viewer3, admin, inputs);

        Console.WriteLine("  reads");
        result["reads"] = await measurer.RunAllAsync(reads);
        result["readPasses"] = measurer.Calm.DeepClone();

        var load = new Load(host, db, manifest, options);
        Console.WriteLine("  playback start");
        var playback = await PlaybackStartsAsync(viewer1, manifest, measurer, host);
        result["playbackStart"] = playback;

        Console.WriteLine("  household load");
        var window = TimeSpan.FromSeconds(_quick ? 12 : options.GetInt("window-seconds", 40));
        var loads = new JsonArray();
        loads.Add(await load.ViewersAsync("viewers.1.direct", [(viewer1, "direct")], window));
        loads.Add(await load.ViewersAsync("viewers.2.direct", [(viewer1, "direct"), (viewer2, "direct")], window));
        loads.Add(await load.ViewersAsync(
            "viewers.3.direct", [(viewer1, "direct"), (viewer2, "direct"), (viewer3, "direct")], window,
            openHome: _ => client.HomeAsync(viewer1, administrator: false)));
        loads.Add(await load.ViewersAsync(
            "viewers.3.mixed", [(viewer1, "direct"), (viewer2, "remux"), (viewer3, "convert")], window));

        Console.WriteLine("  library scan");
        var scanA = await Load.ScanAsync(admin, host, "Scan A", Path.Combine(settings.ScanRoot, "a"));
        Console.WriteLine($"    scan A: {scanA["state"]} {scanA["filesSeen"]} files in {scanA["seconds"]} s ({scanA["filesPerSecond"]} files/s)");
        var viewers3 = new (Api, string)[] { (viewer1, "direct"), (viewer2, "direct"), (viewer3, "direct") };
        loads.Add(await load.ViewersAsync(
            "viewers.3.direct+scan", viewers3, window,
            () => Load.ScanAsync(admin, host, "Scan B", Path.Combine(settings.ScanRoot, "b")),
            _ => client.HomeAsync(viewer1, administrator: false)));
        result["scan"] = new JsonObject { ["alone"] = scanA };
        result["load"] = loads;

        Console.WriteLine("  backlog drain");
        result["drain"] = await DrainAsync(db, manifest, _quick ? 1000 : 10_000, _quick ? 200 : 2_000);

        Console.WriteLine("  rounds and cleanup");
        var rounds = new JsonArray();
        var rss = new List<double>();
        var roundCount = options.GetInt("rounds", 3);
        for (var round = 1; round <= roundCount; round++)
        {
            await load.ViewersAsync(
                $"round.{round}", [(viewer1, "direct"), (viewer2, "remux"), (viewer3, "convert")], TimeSpan.FromSeconds(_quick ? 8 : 15));
            foreach (var scenario in reads.Where(r => r.Name is "home.page" or "catalog.page.first" or "notifications.open").Take(4))
            {
                for (var i = 0; i < 3; i++)
                {
                    await scenario.Call(i);
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(8));
            var reading = host.Read();
            rss.Add(reading.RssBytes / 1048576.0);
            rounds.Add(new JsonObject { ["round"] = round, ["rssMb"] = Stats.Round(reading.RssBytes / 1048576.0), ["threads"] = reading.Threads });
            Console.WriteLine($"    round {round}: rss {reading.RssBytes / 1048576.0:F0} MB, threads {reading.Threads}");
        }

        var cleanup = await CleanUpChecksAsync(host, db, settings, idleConnections, rss);
        cleanup["rounds"] = rounds;
        result["afterLoad"] = cleanup;

        await host.StopAsync();

        if (!options.Has("no-query-pass"))
        {
            Console.WriteLine("  query pass");
            result["queries"] = await QueryPass.RunAsync(options, hostDll, settings, seedDb, outFolder, port + 1, manifest);
        }

        if (!options.Has("no-backlog"))
        {
            Console.WriteLine("  a library that has just landed (black-bar detection backlog)");
            result["newLibraryBackground"] = await Backlog.RunAsync(hostDll, settings, seedDb, outFolder, port + 2, _quick ? 20 : 60);
        }

        result["machineAtEnd"] = Machine();
        result["finishedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        result["durationSeconds"] = Stats.Round(watch.Elapsed.TotalSeconds);
        var path = Path.Combine(outFolder, "result.json");
        await File.WriteAllTextAsync(path, Json.Write(result));
        Console.WriteLine($"run: done in {watch.Elapsed.TotalMinutes:F1} min, {path}");
        var failed = ((JsonArray)cleanup["checks"]!).Count(c => c!["passed"]!.GetValue<bool>() == false);
        Console.WriteLine(failed == 0 ? "after-load checks: all passed" : $"after-load checks: {failed} FAILED");
        return failed == 0 ? 0 : 3;
    }

    /// <summary>What else the machine was doing: the load average and how many processes of the kinds that matter were not ours.</summary>
    internal static JsonObject Machine()
    {
        var load = File.ReadAllText("/proc/loadavg").Split(' ');
        var others = Directory.EnumerateDirectories("/proc")
            .Select(d => { try { return File.ReadAllText(d + "/comm").Trim(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return string.Empty; } })
            .GroupBy(name => name)
            .Where(g => g.Key is "dotnet" or "ffmpeg" or "ffprobe" or "node" or "chrome" or "postgres")
            .ToDictionary(g => g.Key, g => (JsonNode)g.Count());
        return new JsonObject
        {
            ["loadAverage1m"] = double.Parse(load[0], CultureInfo.InvariantCulture),
            ["loadAverage5m"] = double.Parse(load[1], CultureInfo.InvariantCulture),
            ["processesByName"] = new JsonObject(others.Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value))),
        };
    }

    private static void WipeFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    private async Task<JsonObject> PlaybackStartsAsync(Api viewer, Manifest manifest, Measurer measurer, HostProcess host)
    {
        var result = new JsonObject();

        // The range of a file whose stored range is empty is asked of the file itself the first time (ffprobe), then remembered.
        var cold = await PlaybackSession.StartAsync(viewer, manifest.Asset("probe"));
        result["rangeProbe.firstPlay"] = new JsonObject { ["requestMs"] = Stats.Round(cold.Reply.TotalMs), ["status"] = cold.Reply.Status };
        if (cold.Session is not null)
        {
            await cold.Session.StopAsync();
        }

        foreach (var (kind, expected, samples, timeout) in new[]
        {
            ("probe", "DirectPlay", 12, 30), ("direct", "DirectPlay", 15, 30), ("remux", "Remux", 8, 60), ("convert", "Transcode", 5, 90),
        })
        {
            var requests = new List<double>();
            var firstMedia = new List<double>();
            var failures = new List<string>();
            var cpuBefore = host.Read();
            var started = Stopwatch.GetTimestamp();
            var count = measurer.Samples(samples);
            for (var i = 0; i < count + 1; i++)
            {
                var (session, reply) = await PlaybackSession.StartAsync(viewer, manifest.Asset(kind));
                if (session is null)
                {
                    failures.Add($"{reply.Status} {reply.Text()}");
                    continue;
                }

                if (session.Method != expected)
                {
                    failures.Add($"planned {session.Method}, expected {expected}");
                }

                var begun = Stopwatch.GetTimestamp();
                var (first, failure) = await session.FirstMediaAsync(TimeSpan.FromSeconds(timeout));
                if (failure is not null)
                {
                    failures.Add(failure);
                }

                if (i > 0)
                {
                    requests.Add(session.RequestMs);
                    firstMedia.Add(session.RequestMs + first);
                }

                await session.StopAsync();
                GC.KeepAlive(begun);
            }

            var cpuAfter = host.Read();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var entry = new JsonObject
            {
                ["expectedMethod"] = expected,
                ["requestMs"] = Stats.Summarise(requests),
                ["requestToFirstMediaMs"] = Stats.Summarise(firstMedia),
                ["failures"] = new JsonArray(failures.Select(f => (JsonNode)f).ToArray()),
                ["hostTreeCpuSecondsPerStart"] = Stats.Round((cpuAfter.TreeCpuSeconds - cpuBefore.TreeCpuSeconds) / (count + 1)),
                ["note"] = "the first start of each kind is a warm-up and is not in the sample",
            };
            result[kind] = entry;
            Console.WriteLine(
                $"    {kind,-8} {expected,-10} request {entry["requestMs"]!["median"]} ms, first media {entry["requestToFirstMediaMs"]!["median"]} ms "
                + $"(p95 {entry["requestToFirstMediaMs"]!["p95"]}), failures {failures.Count}, wall {elapsed:F0}s");
        }

        return result;
    }

    /// <summary>
    /// Fills the outbox and the command queue as a busy day would and times how long the workers take to empty them. The rows are
    /// written in the shape the product writes them, straight into the tables, because the point is the relay, not the producer.
    /// </summary>
    private static async Task<JsonObject> DrainAsync(Db db, Manifest manifest, int events, int commands)
    {
        var before = await db.OutboxTotalAsync();
        var work = manifest.Work("direct");
        await db.ExecuteAsync(
            "INSERT INTO operations.outbox (id, event_type, payload, idempotency_key, occurred_at, published, attempts) "
            + "SELECT gen_random_uuid(), 'playback.progress-updated', "
            + "jsonb_build_object('sessionId', gen_random_uuid(), 'positionTicks', n * 10000000::bigint, 'isPaused', false, 'seq', n, "
            + "'eventId', gen_random_uuid(), 'occurredAt', now(), 'idempotencyKey', 'perf-drain:' || n), "
            + $"'perf-drain:' || n, now(), false, 0 FROM generate_series(1, {events}) AS n");
        await db.ExecuteAsync(
            "INSERT INTO operations.command (id, command_type, payload, idempotency_key, state, attempts, max_attempts, queued_at) "
            + "SELECT gen_random_uuid(), 'catalog.mark-work-available', "
            + $"jsonb_build_object('workId', '{work}', 'targetId', gen_random_uuid()), "
            + $"'perf-drain-command:' || n, 'Queued', 0, 3, now() FROM generate_series(1, {commands}) AS n");

        var start = Stopwatch.GetTimestamp();
        var peakPending = events;
        long pendingEvents;
        long pendingCommands;
        do
        {
            await Task.Delay(500);
            pendingEvents = await db.OutboxUnpublishedAsync();
            pendingCommands = await db.CommandsInAsync("Queued", "Running");
            peakPending = (int)Math.Max(peakPending, pendingEvents);
        }
        while ((pendingEvents > 0 || pendingCommands > 0) && Stopwatch.GetElapsedTime(start) < TimeSpan.FromMinutes(10));

        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var failedCommands = await db.CommandsInAsync("Failed");
        var dead = await db.OutboxDeadAsync();
        var result = new JsonObject
        {
            ["events"] = events,
            ["commands"] = commands,
            ["secondsToEmpty"] = Stats.Round(seconds),
            ["eventsPerSecond"] = Stats.Round(events / seconds),
            ["stillPendingEvents"] = pendingEvents,
            ["stillPendingCommands"] = pendingCommands,
            ["failedCommands"] = failedCommands,
            ["deadLetteredEvents"] = dead,
            ["outboxRowsBefore"] = before,
            ["note"] = "events and commands are written by the tool in the product's row shape; the sum of both queues drains concurrently",
        };
        Console.WriteLine($"    {events} events and {commands} commands emptied in {seconds:F1} s (pending {pendingEvents}/{pendingCommands}, failed commands {failedCommands})");
        return result;
    }

    /// <summary>
    /// What must be true once the load is over and the viewers have gone: no encoder or probe left running, the transcode folder
    /// empty, no command in flight, no event unpublished, no session open, the connections back to where they were before the
    /// load, and the memory of the process flat across the rounds. Each is polled until it holds or the wait runs out.
    /// </summary>
    private static async Task<JsonObject> CleanUpChecksAsync(HostProcess host, Db db, HostSettings settings, int idleConnections, List<double> rssPerRound)
    {
        var start = Stopwatch.GetTimestamp();
        var deadline = TimeSpan.FromSeconds(120);
        var checks = new JsonArray();

        async Task Check(string name, Func<Task<(bool Passed, string Detail)>> evaluate)
        {
            (bool Passed, string Detail) last = (false, "not evaluated");
            do
            {
                last = await evaluate();
                if (last.Passed)
                {
                    break;
                }

                await Task.Delay(1000);
            }
            while (Stopwatch.GetElapsedTime(start) < deadline);

            checks.Add(new JsonObject
            {
                ["check"] = name,
                ["passed"] = last.Passed,
                ["detail"] = last.Detail,
                ["secondsWaited"] = Stats.Round(Stopwatch.GetElapsedTime(start).TotalSeconds),
            });
            Console.WriteLine($"    {(last.Passed ? "PASS" : "FAIL")} {name}: {last.Detail}");
        }

        await Check("no ffmpeg or ffprobe process is running below the Host", () =>
        {
            var left = host.Descendants().Where(d => d.Name.StartsWith("ffmpeg", StringComparison.Ordinal) || d.Name.StartsWith("ffprobe", StringComparison.Ordinal)).ToList();
            return Task.FromResult((left.Count == 0, left.Count == 0 ? "none" : string.Join(", ", left.Select(l => $"{l.Name}:{l.Pid}"))));
        });
        await Check("the transcode folder is empty", () =>
        {
            var entries = Directory.Exists(settings.TranscodeRoot) ? Directory.EnumerateFileSystemEntries(settings.TranscodeRoot).Count() : 0;
            return Task.FromResult((entries == 0, $"{entries} entries"));
        });
        await Check("no command is running or waiting", async () =>
        {
            var open = await db.CommandsInAsync("Running", "Queued");
            return (open == 0, $"{open} commands queued or running");
        });
        await Check("every outbox event is published and none is dead-lettered", async () =>
        {
            var pending = await db.OutboxUnpublishedAsync();
            var dead = await db.OutboxDeadAsync();
            return (pending == 0 && dead == 0, $"{pending} unpublished, {dead} dead-lettered");
        });
        await Check("no playback session is open", async () =>
        {
            var open = await db.OpenSessionsAsync();
            return (open == 0, $"{open} sessions not ended");
        });
        await Check("database connections are back to the idle count (+2)", async () =>
        {
            var now = await db.ConnectionsAsync();
            return (now <= idleConnections + 2, $"{now} now, {idleConnections} before the load");
        });
        await Check("memory is flat across the last two rounds (growth under 10%)", () =>
        {
            if (rssPerRound.Count < 3)
            {
                return Task.FromResult((true, "fewer than three rounds were asked for"));
            }

            var growth = (rssPerRound[^1] - rssPerRound[^2]) / rssPerRound[^2];
            return Task.FromResult((growth < 0.10, $"rss by round {string.Join(" -> ", rssPerRound.Select(r => r.ToString("F0", CultureInfo.InvariantCulture)))} MB, last step {growth:P1}"));
        });

        return new JsonObject { ["checks"] = checks, ["secondsToQuiet"] = Stats.Round(Stopwatch.GetElapsedTime(start).TotalSeconds) };
    }

    internal static async Task<JsonObject> DescribeEnvironmentAsync(string hostDll, Options options)
    {
        string Cpu()
        {
            var model = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
            return model?.Split(':')[1].Trim() ?? "unknown";
        }

        var memory = File.ReadLines("/proc/meminfo").First(l => l.StartsWith("MemTotal", StringComparison.Ordinal)).Split(':')[1].Trim();
        var ffmpeg = (await Shell.RunAsync("ffmpeg", ["-version"])).Output.Split('\n')[0];
        var dotnet = (await Shell.RunAsync("dotnet", ["--version"])).Output.Trim();
        var kernel = (await Shell.RunAsync("uname", ["-sr"])).Output.Trim();
        var postgres = await new Db("postgres").ScalarAsync<string>("SELECT version()");
        var shared = await new Db("postgres").ScalarAsync<string>("SHOW shared_buffers");
        var maxConnections = await new Db("postgres").ScalarAsync<string>("SHOW max_connections");
        var fsync = await new Db("postgres").ScalarAsync<string>("SHOW fsync");
        var synchronousCommit = await new Db("postgres").ScalarAsync<string>("SHOW synchronous_commit");
        var revision = (await Shell.RunAsync("git", ["-C", Path.GetDirectoryName(hostDll)!, "rev-parse", "--short", "HEAD"])).Output.Trim();
        return new JsonObject
        {
            ["cpu"] = Cpu(),
            ["logicalCores"] = Environment.ProcessorCount,
            ["memory"] = memory,
            ["kernel"] = kernel,
            ["dotnetSdk"] = dotnet,
            ["ffmpeg"] = ffmpeg,
            ["postgres"] = postgres,
            ["postgresSharedBuffers"] = shared,
            ["postgresMaxConnections"] = maxConnections,
            ["postgresPort"] = Defaults.Port,
            ["postgresFsync"] = fsync,
            ["postgresSynchronousCommit"] = synchronousCommit,
            ["hostBuild"] = hostDll.Contains("/Release/", StringComparison.Ordinal) ? "Release" : "Debug",
            ["hostDll"] = hostDll,
            ["revision"] = options.Get("revision", revision),
            ["note"] = "the server and the processors may be shared: otherProcessesCores says what everything else used during each measurement",
        };
    }
}
