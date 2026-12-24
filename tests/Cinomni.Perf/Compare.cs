using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// Puts two result files side by side. Two runs of the same build tell how far apart a repeat lands (the noise a change has
/// to beat); a baseline and a later run tell what a change did. The tool only reports differences, it does not decide
/// whether one is real: that needs the spread of a repeat next to it.
/// </summary>
internal static class Compare
{
    public static int Run(string[] paths, string? markdownPath)
    {
        if (paths.Length != 2)
        {
            Console.Error.WriteLine("Usage: Cinomni.Perf compare <result-a.json> <result-b.json> [--markdown <file>]");
            return 2;
        }

        var a = JsonNode.Parse(File.ReadAllText(paths[0]))!;
        var b = JsonNode.Parse(File.ReadAllText(paths[1]))!;
        var text = new StringBuilder();
        void Line(string line = "")
        {
            Console.WriteLine(line);
            text.AppendLine(line);
        }

        Line($"A: {a["label"]} ({a["startedAt"]})   B: {b["label"]} ({b["startedAt"]})");
        Line();
        Line("## Reads (median ms, p95 ms; B relative to A)");
        Line();
        Line("| scenario | actor | n | A median | B median | B/A | A p95 | B p95 | B/A | bytes A | bytes B |");
        Line("|---|---|---|---|---|---|---|---|---|---|---|");

        var ratios = new List<double>();
        var p95Ratios = new List<double>();
        var byKey = ((JsonArray)b["reads"]!).ToDictionary(r => Key(r!), r => r!);
        foreach (var read in (JsonArray)a["reads"]!)
        {
            if (!byKey.TryGetValue(Key(read!), out var other))
            {
                continue;
            }

            var am = Number(read!["ms"]!["median"]);
            var bm = Number(other["ms"]!["median"]);
            var ap = Number(read!["ms"]!["p95"]);
            var bp = Number(other["ms"]!["p95"]);
            var ratio = am > 0 ? bm / am : double.NaN;
            var p95Ratio = ap > 0 ? bp / ap : double.NaN;
            if (!double.IsNaN(ratio) && am >= 5)
            {
                ratios.Add(ratio);
            }

            if (!double.IsNaN(p95Ratio) && ap >= 5)
            {
                p95Ratios.Add(p95Ratio);
            }

            Line(
                $"| {read["name"]} | {read["actor"]} | {read["n"]}/{other["n"]} | {Format(am)} | {Format(bm)} | {Format(ratio)} | {Format(ap)} | {Format(bp)} | {Format(p95Ratio)} "
                + $"| {Number(read["bytes"]!["median"]):N0} | {Number(other["bytes"]!["median"]):N0} |");
        }

        Line();
        if (ratios.Count > 0)
        {
            var spreads = ratios.Select(r => Math.Abs(r - 1)).ToList();
            Line(
                $"Across {ratios.Count} scenarios with a median of at least 5 ms: median difference {Stats.Median(spreads):P1}, "
                + $"p95 of the difference {Stats.Percentile(spreads, 0.95):P1}, largest {spreads.Max():P1}; "
                + $"{spreads.Count(s => s > 0.10)} differ by more than 10%, {spreads.Count(s => s > 0.25)} by more than 25%.");
            var p95Spreads = p95Ratios.Select(r => Math.Abs(r - 1)).ToList();
            Line(
                $"The p95 of the same scenarios: median difference {Stats.Median(p95Spreads):P1}, p95 of the difference {Stats.Percentile(p95Spreads, 0.95):P1}, "
                + $"largest {p95Spreads.Max():P1}.");
        }

        Line();
        Line("## Playback start (median ms from request to first media)");
        Line();
        foreach (var kind in new[] { "probe", "direct", "remux", "convert" })
        {
            var am = Number(a["playbackStart"]![kind]!["requestToFirstMediaMs"]!["median"]);
            var bm = Number(b["playbackStart"]![kind]!["requestToFirstMediaMs"]!["median"]);
            Line($"- {kind}: A {Format(am)}  B {Format(bm)}  B/A {Format(am > 0 ? bm / am : double.NaN)}");
        }

        Line();
        Line("## Household load");
        Line();
        var loadsB = ((JsonArray)b["load"]!).ToDictionary(l => l!["name"]!.GetValue<string>(), l => l!);
        foreach (var load in (JsonArray)a["load"]!)
        {
            var name = load!["name"]!.GetValue<string>();
            if (!loadsB.TryGetValue(name, out var other))
            {
                continue;
            }

            Line(
                $"- {name}: progress report median A {Format(Number(load["progressReportMs"]!["median"]))} / B {Format(Number(other["progressReportMs"]!["median"]))} ms, "
                + $"cpu A {Format(Number(load["resources"]!["hostCpuPercentOfOneCore"]))} / B {Format(Number(other["resources"]!["hostCpuPercentOfOneCore"]))} % of a core, "
                + $"peak rss A {Format(Number(load["resources"]!["peakRssMb"]))} / B {Format(Number(other["resources"]!["peakRssMb"]))} MB");
        }

        Line();
        Line($"Cold start to ready, median: A {Format(Number(a["coldStartToReadyMs"]!["sample"]!["median"]))} ms, B {Format(Number(b["coldStartToReadyMs"]!["sample"]!["median"]))} ms.");
        Line($"Scan of the first folder: A {a["scan"]!["alone"]!["filesPerSecond"]} files/s, B {b["scan"]!["alone"]!["filesPerSecond"]} files/s.");
        Line($"Drain: A {a["drain"]!["secondsToEmpty"]} s, B {b["drain"]!["secondsToEmpty"]} s.");

        if (markdownPath is not null)
        {
            File.WriteAllText(markdownPath, text.ToString());
        }

        return 0;
    }

    private static string Key(JsonNode read) => $"{read["name"]}@{read["actor"]}";

    private static double Number(JsonNode? node) => node is null ? double.NaN : node.GetValue<double>();

    private static string Format(double value) => double.IsNaN(value) ? "-" : value.ToString("0.##", CultureInfo.InvariantCulture);
}
