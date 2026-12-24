using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// Where the tool keeps what it makes and the fixed names the seed and the run agree on. Everything is a
/// default of a command-line option: nothing here is read from the environment of a particular machine.
/// </summary>
internal static class Defaults
{
    public const string Host = "127.0.0.1";

    /// <summary>The development server's port; CINOMNI_PERF_PG_PORT points the tool at a server of its own instead.</summary>
    public static readonly int Port = int.TryParse(Environment.GetEnvironmentVariable("CINOMNI_PERF_PG_PORT"), out var port) ? port : 5442;

    public const string User = "cinomni";

    public const string Password = "cinomni_dev";

    public const string SeedDatabase = "cinomni_perf_seed";

    public const string RunDatabase = "cinomni_perf_run";

    public const string AdminName = "perf-admin";

    public const string ViewerPassword = "Perf-Fixture-Pass-2026";

    public static string ViewerName(int number) => $"perf-viewer-{number}";

    public static string DataRoot =>
        Environment.GetEnvironmentVariable("CINOMNI_PERF_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "cinomni-perf");

    public static string ConnectionString(string database) =>
        $"Host={Host};Port={Port};Database={database};Username={User};Password={Password};Maximum Pool Size=20";
}

/// <summary>Median and percentile arithmetic over one sample, the way every number in a report is made.</summary>
internal static class Stats
{
    /// <summary>The value at or below which the given share of the sample lies (nearest rank, no interpolation).</summary>
    public static double Percentile(IReadOnlyList<double> sample, double share)
    {
        if (sample.Count == 0)
        {
            return double.NaN;
        }

        var sorted = sample.OrderBy(v => v).ToArray();
        var rank = (int)Math.Ceiling(share * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    public static double Median(IReadOnlyList<double> sample)
    {
        if (sample.Count == 0)
        {
            return double.NaN;
        }

        var sorted = sample.OrderBy(v => v).ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    public static JsonObject Summarise(IReadOnlyList<double> sample) => new()
    {
        ["n"] = sample.Count,
        ["median"] = Round(Median(sample)),
        ["p95"] = Round(Percentile(sample, 0.95)),
        ["min"] = Round(sample.Count == 0 ? double.NaN : sample.Min()),
        ["max"] = Round(sample.Count == 0 ? double.NaN : sample.Max()),
    };

    public static double Round(double value) => double.IsNaN(value) ? 0 : Math.Round(value, 2);
}

internal static class Json
{
    public static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static string Write(JsonNode node) => node.ToJsonString(Pretty);
}

/// <summary>Runs an outside program and returns what it printed; used for ffmpeg, ffprobe and psql-free probes.</summary>
internal static class Shell
{
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string file, IEnumerable<string> arguments, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {file}.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output, await error);
    }
}

internal sealed class Options
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public Options(IEnumerable<string> args)
    {
        string? pending = null;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (pending is not null)
                {
                    _values[pending] = "true";
                }

                var eq = arg.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    _values[arg[2..eq]] = arg[(eq + 1)..];
                    pending = null;
                }
                else
                {
                    pending = arg[2..];
                }
            }
            else if (pending is not null)
            {
                _values[pending] = arg;
                pending = null;
            }
        }

        if (pending is not null)
        {
            _values[pending] = "true";
        }
    }

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public string Get(string key, string fallback) => Get(key) ?? fallback;

    public int GetInt(string key, int fallback) => Get(key) is { } text ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : fallback;

    public bool Has(string key) => _values.ContainsKey(key);
}
