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
        if (a["pages"] is JsonArray pagesA && b["pages"] is JsonArray pagesB)
        {
            Pages(pagesA, pagesB, Line);
            return Written(text, markdownPath);
        }

        Line("## Reads (ms; B relative to A)");
        Line();
        Line("| scenario | actor | n | median A | median B | B/A | min A | min B | B/A | p95 A | p95 B | cpu ms A | cpu ms B | rows A | rows B | others A | others B | bytes same | in-run pass spread A | B |");
        Line("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

        var medians = new List<double>();
        var minimums = new List<double>();
        var p95s = new List<double>();
        var cpus = new List<double>();
        var passSpreadsA = new List<double>();
        var passSpreadsB = new List<double>();
        var byKey = ((JsonArray)b["reads"]!).ToDictionary(r => Key(r!), r => r!);
        foreach (var read in (JsonArray)a["reads"]!)
        {
            if (read is null || !byKey.TryGetValue(Key(read), out var other))
            {
                continue;
            }

            var am = Number(read["ms"]!["median"]);
            var bm = Number(other["ms"]!["median"]);
            var an = Number(read["ms"]!["min"]);
            var bn = Number(other["ms"]!["min"]);
            var ap = Number(read["ms"]!["p95"]);
            var bp = Number(other["ms"]!["p95"]);
            var ac = Number(read["hostCpuMsPerCall"]);
            var bc = Number(other["hostCpuMsPerCall"]);
            var spreadA = PassSpread(read);
            var spreadB = PassSpread(other);
            if (am >= 5)
            {
                medians.Add(Relative(am, bm));
                minimums.Add(Relative(an, bn));
                p95s.Add(Relative(ap, bp));
                passSpreadsA.Add(spreadA);
                passSpreadsB.Add(spreadB);
            }

            if (ac >= 1)
            {
                cpus.Add(Relative(ac, bc));
            }

            Line(
                $"| {read["name"]} | {read["actor"]} | {read["n"]}/{other["n"]} | {Format(am)} | {Format(bm)} | {Format(Ratio(am, bm))} | {Format(an)} | {Format(bn)} | {Format(Ratio(an, bn))} "
                + $"| {Format(ap)} | {Format(bp)} | {Format(ac)} | {Format(bc)} | {Number(read["db"]!["rowsReturnedPerCall"]):N0} | {Number(other["db"]!["rowsReturnedPerCall"]):N0} "
                + $"| {Format(Number(read["otherProcessesCores"]!["median"]))} | {Format(Number(other["otherProcessesCores"]!["median"]))} "
                + $"| {(Number(read["bytes"]!["median"]) == Number(other["bytes"]!["median"]) ? "yes" : "NO")} | {spreadA:P0} | {spreadB:P0} |");
        }

        Line();
        Line("How far apart two runs of the same build landed, as |B/A - 1| over the scenarios whose median is at least 5 ms:");
        Line();
        Line("| statistic | scenarios | median difference | p95 of the difference | largest | over 10% | over 25% |");
        Line("|---|---|---|---|---|---|---|");
        void Spread(string name, List<double> relative) => Line(
            $"| {name} | {relative.Count} | {Stats.Median(relative):P1} | {Stats.Percentile(relative, 0.95):P1} | {(relative.Count == 0 ? 0 : relative.Max()):P1} "
            + $"| {relative.Count(r => r > 0.10)} | {relative.Count(r => r > 0.25)} |");
        Spread("median wall time", medians);
        Spread("minimum wall time", minimums);
        Spread("p95 wall time", p95s);
        Spread("Host CPU per call (at least 1 ms)", cpus);
        Line();
        Line(
            $"Within one run, the three passes' medians of the same scenario differ from their own median by {Stats.Median(passSpreadsA):P0} (A) and {Stats.Median(passSpreadsB):P0} (B) at the median scenario.");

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
                + $"peak rss A {Format(Number(load["resources"]!["peakRssMb"]))} / B {Format(Number(other["resources"]!["peakRssMb"]))} MB, "
                + $"other processes A {Format(Number(load["resources"]!["otherProcessesCores"]))} / B {Format(Number(other["resources"]!["otherProcessesCores"]))} cores");
        }

        Line();
        Line($"Cold start to ready, median: A {Format(Number(a["coldStartToReadyMs"]!["sample"]!["median"]))} ms, B {Format(Number(b["coldStartToReadyMs"]!["sample"]!["median"]))} ms.");
        Line($"Scan of the first folder: A {a["scan"]!["alone"]!["filesPerSecond"]} files/s, B {b["scan"]!["alone"]!["filesPerSecond"]} files/s.");
        Line($"Drain: A {a["drain"]!["secondsToEmpty"]} s, B {b["drain"]!["secondsToEmpty"]} s.");

        return Written(text, markdownPath);
    }

    private static int Written(StringBuilder text, string? markdownPath)
    {
        if (markdownPath is not null)
        {
            File.WriteAllText(markdownPath, text.ToString());
        }

        return 0;
    }

    /// <summary>Two results of <c>pages</c>: every page with what it cost in each, A first.</summary>
    private static void Pages(JsonArray a, JsonArray b, Action<string> line)
    {
        line("| page | account | median ms | p95 ms | bytes | gzip | brotli | requests | commands | rows read | cpu ms | peak MB, one | peak MB, four | errors |");
        line("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        var byKey = b.ToDictionary(page => Key(page!), page => page!);
        foreach (var page in a.OfType<JsonNode>().Where(page => byKey.ContainsKey(Key(page))))
        {
            var other = byKey[Key(page)];
            string Both(Func<JsonNode, JsonNode?> read) => $"{Format(Number(read(page)))} -> {Format(Number(read(other)))}";
            line(
                $"| {page["name"]} | {page["actor"]} | {Both(p => p["ms"]!["median"])} | {Both(p => p["ms"]!["p95"])} | {Both(p => p["bytes"])} "
                + $"| {Both(p => p["bytesGzip"])} | {Both(p => p["bytesBrotli"])} | {Both(p => p["requests"])} | {Both(p => p["commands"])} "
                + $"| {Both(p => p["rowsRead"])} | {Both(p => p["hostCpuMs"])} | {Both(p => p["peakRssMb"])} | {Both(p => p["peakRssMbTogether"])} | {Both(p => p["errors"])} |");
        }
    }

    private static double Ratio(double a, double b) => a > 0 ? b / a : double.NaN;

    private static double Relative(double a, double b) => a > 0 ? Math.Abs(b / a - 1) : 0;

    /// <summary>How far the slowest and fastest pass of a scenario lie apart, relative to the middle one: the noise inside a single run.</summary>
    private static double PassSpread(JsonNode read)
    {
        var passes = ((JsonArray)read["passMedianMs"]!).Select(p => p!.GetValue<double>()).ToList();
        var middle = Stats.Median(passes);
        return middle > 0 ? (passes.Max() - passes.Min()) / middle : 0;
    }

    private static string Key(JsonNode read) => $"{read["name"]}@{read["actor"]}";

    private static double Number(JsonNode? node) => node is null ? double.NaN : node.GetValue<double>();

    private static string Format(double value) => double.IsNaN(value) ? "-" : value.ToString("0.##", CultureInfo.InvariantCulture);
}
