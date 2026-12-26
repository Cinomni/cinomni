using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// The last step of a prepared copy: the converted video pieces joined into one MP4 file, with the sound
/// encoded from the source in one pass. Every path is one the caller confined.
/// </summary>
/// <param name="SourcePath">The library file the sound is read from.</param>
/// <param name="SegmentListPath">The concat list naming the video pieces, beside them.</param>
/// <param name="OutputPath">Where the MP4 is written; the caller moves it into place once it is whole.</param>
/// <param name="AudioStreamIndex">The source's audio stream to carry, or null for a file with none.</param>
/// <param name="VideoStartSeconds">
/// How long after the source's start its picture begins. The pieces start at zero, so this puts the
/// picture back where it was against the sound.
/// </param>
public sealed record CopyAssembly(
    string SourcePath,
    string SegmentListPath,
    string OutputPath,
    int? AudioStreamIndex,
    int AudioBitrateKbps,
    int? AudioChannels,
    double VideoStartSeconds);

/// <summary>How an assembly ended: whether the file was written, the exit code and the end of FFmpeg's stderr.</summary>
public sealed record CopyAssemblyResult(bool Succeeded, int? ExitCode, string Diagnostics);

/// <summary>
/// Port to FFmpeg for the last step of a prepared copy. The production adapter runs FFmpeg by argv like
/// every other one; tests substitute a fake that writes a file.
/// </summary>
public interface IPreparedCopyAssembler
{
    /// <summary>How long after the file's start its first video stream begins; 0 when it cannot tell.</summary>
    Task<double> VideoStartAsync(string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the copy. Never throws for FFmpeg's own failure: that is the result. <paramref name="started"/>
    /// is told the process's id and start once it runs, so a later run can stop exactly that process if
    /// this host dies first.
    /// </summary>
    Task<CopyAssemblyResult> AssembleAsync(
        CopyAssembly assembly,
        TimeSpan timeout,
        Func<int?, DateTimeOffset?, Task>? started = null,
        CancellationToken cancellationToken = default);
}

/// <summary>What a host without FFmpeg (a test host) joins with: nothing, so a copy fails at its last step.</summary>
public sealed class UnavailablePreparedCopyAssembler : IPreparedCopyAssembler
{
    public Task<double> VideoStartAsync(string sourcePath, CancellationToken cancellationToken = default) => Task.FromResult(0d);

    public Task<CopyAssemblyResult> AssembleAsync(
        CopyAssembly assembly,
        TimeSpan timeout,
        Func<int?, DateTimeOffset?, Task>? started = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CopyAssemblyResult(false, null, "No FFmpeg is configured to join prepared copies."));
}

/// <summary>
/// Production <see cref="IPreparedCopyAssembler"/>. Joining copies the video as it is, so it costs reading
/// the pieces and the source's sound once: minutes for a film, bounded by the caller's timeout.
/// </summary>
public sealed class FfmpegPreparedCopyAssembler(
    FfmpegEncoderOptions options,
    ILogger<FfmpegPreparedCopyAssembler> logger) : IPreparedCopyAssembler
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The most of ffprobe's answer read: two start times fit in a few hundred bytes.</summary>
    private const int MaxProbeOutput = 64 * 1024;

    public async Task<double> VideoStartAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.ProbeBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in ProbeArguments(sourcePath))
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(ProbeTimeout);
            process.Start();
            var stdout = ReadBoundedAsync(process.StandardOutput, bounded.Token);
            var stderr = process.StandardError.ReadToEndAsync(bounded.Token);
            try
            {
                await process.WaitForExitAsync(bounded.Token);
                await stderr;
            }
            catch (OperationCanceledException)
            {
                // Bounded or cancelled, the probe goes either way; only the caller's own cancellation is thrown on.
                Kill(process);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return 0;
            }

            return process.ExitCode == 0 && await stdout is { } json ? ParseVideoStart(json) : 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // Never the path: it is the viewer's library layout.
            logger.LogWarning("Could not read where a video's picture starts: {Reason}", ex.GetType().Name);
            return 0;
        }
    }

    public async Task<CopyAssemblyResult> AssembleAsync(
        CopyAssembly assembly,
        TimeSpan timeout,
        Func<int?, DateTimeOffset?, Task>? started = null,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.BinaryPath,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in Arguments(assembly))
        {
            startInfo.ArgumentList.Add(arg);
        }

        FfmpegProcess process;
        try
        {
            process = FfmpegProcess.Start(startInfo);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new CopyAssemblyResult(false, null, $"FFmpeg could not be started ({ex.GetType().Name}).");
        }

        await using (process)
        {
            process.Deprioritize();
            if (started is not null)
            {
                await started(process.ProcessId, process.StartedAt);
            }

            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(bounded.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new CopyAssemblyResult(false, null, "Joining the copy took longer than it is allowed.");
            }

            var code = process.ExitCode;
            return new CopyAssemblyResult(code == 0, code, process.Diagnostics);
        }
    }

    /// <summary>Pure: the argv that joins the pieces and encodes the sound. Exposed for the tests.</summary>
    internal static IReadOnlyList<string> Arguments(CopyAssembly assembly)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-nostdin", "-y" };
        if (assembly.VideoStartSeconds > 0 && double.IsFinite(assembly.VideoStartSeconds))
        {
            args.AddRange(["-itsoffset", assembly.VideoStartSeconds.ToString("0.######", CultureInfo.InvariantCulture)]);
        }

        // The concat demuxer's default "safe" mode only opens plain names beside the list: a list that
        // somehow named another path would be refused, not followed.
        args.AddRange(["-f", "concat", "-i", assembly.SegmentListPath, "-i", assembly.SourcePath, "-map", "0:v:0"]);
        if (assembly.AudioStreamIndex is { } audio)
        {
            args.AddRange(["-map", "1:" + audio.ToString(CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-map_metadata", "-1", "-map_chapters", "-1", "-c:v", "copy"]);
        if (assembly.AudioStreamIndex is not null)
        {
            args.AddRange(["-c:a", "aac", "-b:a", Math.Clamp(assembly.AudioBitrateKbps, 64, 640).ToString(CultureInfo.InvariantCulture) + "k"]);
            if (assembly.AudioChannels is { } channels and > 0)
            {
                args.AddRange(["-ac", channels.ToString(CultureInfo.InvariantCulture)]);
            }

            args.AddRange(["-af", FfmpegCommand.AacLayoutFilter]);
        }

        args.AddRange(["-movflags", "+faststart", "-f", "mp4", assembly.OutputPath]);
        return args;
    }

    internal static IReadOnlyList<string> ProbeArguments(string sourcePath) =>
    [
        "-v", "error", "-select_streams", "v:0", "-print_format", "json",
        "-show_entries", "stream=start_time:format=start_time", sourcePath,
    ];

    /// <summary>Pure: how far after the file's start its first video stream begins, never below zero.</summary>
    internal static double ParseVideoStart(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var file = root.TryGetProperty("format", out var format) ? Seconds(format) : null;
            var video = root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() > 0
                    ? Seconds(streams[0])
                    : null;
            return file is { } f && video is { } v && v > f ? Math.Min(v - f, 60) : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static double? Seconds(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("start_time", out var value)
        && value.ValueKind == JsonValueKind.String
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds)
            ? seconds
            : null;

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var text = new System.Text.StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (text.Length + read > MaxProbeOutput)
            {
                return null;
            }

            text.Append(buffer, 0, read);
        }

        return text.ToString();
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Already gone.
        }
    }
}
