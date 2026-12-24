using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// Finds where a copy of a video can begin. Copied, not converted, the picture can only start at a
/// keyframe, so a stream that is to start near a viewer's place starts at the last one before it, and the
/// player has to be told exactly which that is.
/// </summary>
public interface IKeyframeLocator
{
    /// <summary>
    /// The time of the last keyframe at or before <paramref name="seconds"/>, both counted from the start
    /// of the file, or null when it cannot be told. A file whose clock does not start at exactly zero can
    /// put it a fraction of a second after.
    /// </summary>
    Task<double?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default);
}

/// <summary>The locator a host without FFmpeg gets: it never knows, so a copy starts at the beginning.</summary>
public sealed class UnknownKeyframeLocator : IKeyframeLocator
{
    public Task<double?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default) =>
        Task.FromResult<double?>(null);
}

/// <summary>
/// Production <see cref="IKeyframeLocator"/>: ffprobe seeks through the file's own index and reads one
/// packet. Argv, no shell, a bounded time; a viewer is waiting for the answer.
/// </summary>
public sealed class FfprobeKeyframeLocator(FfmpegEncoderOptions options, ILogger<FfprobeKeyframeLocator> logger) : IKeyframeLocator
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// ffprobe seeks by the file's own clock and FFmpeg from the file's start. They are the same thing in
    /// a file whose clock starts at about zero. A recording whose clock starts anywhere is not answered for:
    /// such a transport stream has no index either, and its seeks are approximate.
    /// </summary>
    private const double LatestStart = 0.5;

    public async Task<double?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default)
    {
        if (seconds <= 0 || !double.IsFinite(seconds))
        {
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = options.ProbeBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(path, seconds))
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(Timeout);
            process.Start();
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(bounded.Token);
                var stderr = process.StandardError.ReadToEndAsync(bounded.Token);
                await process.WaitForExitAsync(bounded.Token);
                await stderr;
                return process.ExitCode == 0 ? Parse(await stdout, seconds) : null;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return null;
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or JsonException)
        {
            // Never the path: it is the viewer's library layout.
            logger.LogWarning("Could not find a keyframe to start a stream at: {Reason}", exception.GetType().Name);
            return null;
        }
    }

    internal static IReadOnlyList<string> Arguments(string path, double seconds) =>
    [
        "-v", "error", "-select_streams", "v:0",
        "-read_intervals", $"{seconds.ToString("0.###", CultureInfo.InvariantCulture)}%+#1",
        "-show_entries", "packet=pts_time,flags:format=start_time", "-print_format", "json", path,
    ];

    /// <summary>Pure: ffprobe's one packet to a time in the file, or null when it is not the keyframe asked for.</summary>
    internal static double? Parse(string json, double seconds)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("packets", out var packets) || packets.ValueKind != JsonValueKind.Array || packets.GetArrayLength() == 0)
        {
            return null;
        }

        var start = root.TryGetProperty("format", out var format) ? Number(format, "start_time") : null;
        if (start is not { } zero || Math.Abs(zero) > LatestStart
            || Number(packets[0], "pts_time") is not { } time
            || !packets[0].TryGetProperty("flags", out var flags)
            || flags.GetString()?.StartsWith('K') != true)
        {
            return null;
        }

        var keyframe = time - zero;
        return keyframe >= 0 && keyframe <= seconds + LatestStart ? keyframe : null;
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number)
            ? number
            : null;
}
