using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Encoding;

/// <summary>A keyframe, both times in seconds from the start of the file.</summary>
/// <param name="Seconds">When it is shown.</param>
/// <param name="StoredAtSeconds">
/// When it is read: a little before it is shown, in a video whose frames are stored out of order. Set only for a
/// file with no index of its keyframes, where FFmpeg cannot find the keyframe itself and has to be told to
/// begin reading before it. Null where the file's own index does that.
/// </param>
public sealed record Keyframe(double Seconds, double? StoredAtSeconds = null);

/// <summary>
/// Finds where a stream that starts part way into a file can begin. Copied, not converted, the picture can only
/// start at a keyframe, so a stream that is to start near a viewer's place starts at the last one before it, and
/// the player has to be told exactly which that is. Converted, it can start anywhere, but decoding begins at a
/// keyframe all the same.
/// </summary>
public interface IKeyframeLocator
{
    /// <summary>
    /// The last keyframe at or before <paramref name="seconds"/>, counted from the start of the file, or null when
    /// it cannot be told. A file whose clock does not start at exactly zero can put it a fraction of a second after.
    /// </summary>
    Task<Keyframe?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default);
}

/// <summary>The locator a host without FFmpeg gets: it never knows, so a copy starts at the beginning.</summary>
public sealed class UnknownKeyframeLocator : IKeyframeLocator
{
    public Task<Keyframe?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default) =>
        Task.FromResult<Keyframe?>(null);
}

/// <summary>
/// Production <see cref="IKeyframeLocator"/>: ffprobe seeks through the file's own index and reads one packet.
/// A transport or program stream has no index, and a seek there lands on whatever frame is nearest, so the
/// frames before the place are read instead, a longer stretch of them each time, until one is a keyframe.
/// Argv, no shell, a bounded time; a viewer is waiting for the answer.
/// </summary>
public sealed class FfprobeKeyframeLocator(FfmpegEncoderOptions options, ILogger<FfprobeKeyframeLocator> logger) : IKeyframeLocator
{
    /// <summary>For the whole answer, however many times ffprobe is asked.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// ffprobe seeks by the file's own clock and FFmpeg from the file's start. They are the same thing in a file
    /// whose clock starts at about zero, and an indexed file whose clock starts anywhere else is not answered for.
    /// </summary>
    private const double LatestStart = 0.5;

    /// <summary>
    /// How far back a file with no index is read for a keyframe, in seconds. Broadcasts and discs have one at
    /// least every two; the common encoders put them up to ten apart unless told otherwise.
    /// </summary>
    private static readonly double[] Stretches = [3, 12, 40];

    public async Task<Keyframe?> BeforeAsync(string path, double seconds, CancellationToken cancellationToken = default)
    {
        if (seconds <= 0 || !double.IsFinite(seconds))
        {
            return null;
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Timeout);
        try
        {
            if (await ProbeAsync(Arguments(path, seconds), bounded.Token) is not { } answer)
            {
                return null;
            }

            return StartWithoutIndex(answer) is { } start
                ? await ReadBackAsync(path, start, seconds, bounded.Token)
                : Parse(answer, seconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or JsonException)
        {
            // Never the path: it is the viewer's library layout.
            logger.LogWarning("Could not find a keyframe to start a stream at: {Reason}", exception.GetType().Name);
            return null;
        }
    }

    private async Task<Keyframe?> ReadBackAsync(string path, double start, double seconds, CancellationToken cancellationToken)
    {
        foreach (var stretch in Stretches)
        {
            if (await ProbeAsync(StretchArguments(path, start, seconds, stretch), cancellationToken) is not { } answer)
            {
                return null;
            }

            if (LastKeyframe(answer, start, seconds) is { } keyframe)
            {
                return keyframe;
            }

            if (stretch >= seconds)
            {
                return null; // read from the start of the file already
            }
        }

        return null;
    }

    /// <summary>What ffprobe printed, or null when it failed.</summary>
    private async Task<string?> ProbeAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.ProbeBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            await stderr;
            return process.ExitCode == 0 ? await stdout : null;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    internal static IReadOnlyList<string> Arguments(string path, double seconds) =>
    [
        "-v", "error", "-select_streams", "v:0", "-read_intervals", $"{Number(seconds)}%+#1",
        "-show_entries", "packet=pts_time,flags:format=start_time,format_name", "-print_format", "json", path,
    ];

    /// <summary>
    /// The frames of the last <paramref name="stretch"/> seconds before the place, by the file's own clock. One that
    /// reaches the start of the file is read without a seek, which would land after the first keyframe.
    /// </summary>
    internal static IReadOnlyList<string> StretchArguments(string path, double start, double seconds, double stretch) =>
    [
        "-v", "error", "-select_streams", "v:0",
        "-read_intervals",
        $"{(stretch < seconds ? Number(start + seconds - stretch) : string.Empty)}%{Number(start + seconds + 0.01)}",
        "-show_entries", "packet=pts_time,dts_time,flags", "-print_format", "json", path,
    ];

    /// <summary>Pure: where the clock of a file with no index starts, or null for a file that has one (or does not say).</summary>
    internal static double? StartWithoutIndex(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("format", out var format)
            && format.TryGetProperty("format_name", out var name) && name.GetString() is "mpegts" or "mpeg"
                ? Number(format, "start_time")
                : null;
    }

    /// <summary>Pure: ffprobe's one packet to a time in the file, or null when it is not the keyframe asked for.</summary>
    internal static Keyframe? Parse(string json, double seconds)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var start = root.TryGetProperty("format", out var format) ? Number(format, "start_time") : null;
        if (Packets(root) is not [var packet, ..]
            || start is not { } zero || Math.Abs(zero) > LatestStart
            || Number(packet, "pts_time") is not { } time
            || !IsKeyframe(packet))
        {
            return null;
        }

        var keyframe = time - zero;
        return keyframe >= 0 && keyframe <= seconds + LatestStart ? new Keyframe(keyframe) : null;
    }

    /// <summary>Pure: the last keyframe shown no later than the place, among the frames of a stretch.</summary>
    internal static Keyframe? LastKeyframe(string json, double start, double seconds)
    {
        using var document = JsonDocument.Parse(json);
        Keyframe? last = null;
        foreach (var packet in Packets(document.RootElement))
        {
            if (IsKeyframe(packet) && Number(packet, "pts_time") - start is { } shown && shown >= 0 && shown <= seconds)
            {
                last = new Keyframe(shown, Math.Max(0, (Number(packet, "dts_time") - start) ?? shown));
            }
        }

        return last;
    }

    private static JsonElement[] Packets(JsonElement root) =>
        root.TryGetProperty("packets", out var packets) && packets.ValueKind == JsonValueKind.Array ? [.. packets.EnumerateArray()] : [];

    private static bool IsKeyframe(JsonElement packet) =>
        packet.TryGetProperty("flags", out var flags) && flags.GetString()?.StartsWith('K') == true;

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number)
            ? number
            : null;
}
