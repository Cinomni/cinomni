using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// A library that has just landed: nothing in it has been looked at for black bars, which the Host does in the background with
/// one FFmpeg per file. The run's other scenarios start from a library where that is done; this one measures the work itself, for a
/// fixed time, and says how long the whole library would take at the rate seen.
/// </summary>
internal static class Backlog
{
    public static async Task<JsonObject> RunAsync(string hostDll, HostSettings main, string seedDb, string outFolder, int port, int seconds)
    {
        var database = "cinomni_perf_backlog";
        await Db.CloneAsync(seedDb, database);
        var db = new Db(database);
        var total = await db.ScalarAsync<long>("SELECT count(*) FROM playback.picture_areas");
        await db.ExecuteAsync("DELETE FROM playback.picture_areas");

        var settings = new HostSettings(database, main.DataRoot);
        await using var host = new HostProcess(hostDll, settings, port, Path.Combine(outFolder, "host-backlog.log"));
        await host.StartAsync(TimeSpan.FromMinutes(2));
        var started = Stopwatch.GetTimestamp();
        var cpuStart = host.Read();
        var watch = new List<(double Seconds, long Decided)>();
        var maxEncoders = 0;
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(seconds))
        {
            await Task.Delay(1000);
            maxEncoders = Math.Max(maxEncoders, host.Descendants().Count(d => d.Name.StartsWith("ff", StringComparison.Ordinal)));
            watch.Add((Stopwatch.GetElapsedTime(started).TotalSeconds, await db.ScalarAsync<long>("SELECT count(*) FROM playback.picture_areas WHERE state <> 'Pending'")));
        }

        var cpuEnd = host.Read();
        var wall = (cpuEnd.At - cpuStart.At).TotalSeconds;
        var decided = watch[^1].Decided;
        var rate = decided / wall;
        var requested = await db.ScalarAsync<long>("SELECT count(*) FROM playback.picture_areas");
        await host.StopAsync();
        var result = new JsonObject
        {
            ["filesInLibrary"] = total,
            ["rowsRequestedAtStart"] = requested,
            ["windowSeconds"] = Stats.Round(wall),
            ["filesChecked"] = decided,
            ["filesPerSecond"] = Stats.Round(rate),
            ["hostTreeCpuPercentOfOneCore"] = Stats.Round((cpuEnd.TreeCpuSeconds - cpuStart.TreeCpuSeconds) / wall * 100),
            ["maxConcurrentFfmpeg"] = maxEncoders,
            ["minutesToCheckTheWholeLibraryAtThisRate"] = Stats.Round(rate > 0 ? total / rate / 60 : double.NaN),
            ["note"] = "the library of the other scenarios has this work already done; this is what a newly landed library costs in the background",
        };
        Console.WriteLine(
            $"    {decided} of {total} files checked in {wall:F0} s ({rate:F2} files/s), {result["hostTreeCpuPercentOfOneCore"]}% of a core, "
            + $"whole library in about {result["minutesToCheckTheWholeLibraryAtThisRate"]} min");
        return result;
    }
}
