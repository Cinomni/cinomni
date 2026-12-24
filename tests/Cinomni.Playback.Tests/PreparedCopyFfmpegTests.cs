using System.Diagnostics;
using System.Globalization;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Playback.Tests;

/// <summary>
/// A fact that needs FFmpeg and ffprobe on the PATH. Skipped where they are not, which is every CI runner
/// without them; run where they are, it checks the argv against the real binaries rather than against
/// what the argv was expected to be.
/// </summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Available = new(() => Runs("ffmpeg") && Runs("ffprobe"));

    public FfmpegFactAttribute()
    {
        if (!Available.Value)
        {
            Skip = "FFmpeg and ffprobe are not on the PATH.";
        }
    }

    private static bool Runs(string binary)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(binary, "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null)
            {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            return process.WaitForExit(10_000) && process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// A prepared copy made by the real FFmpeg: a pass cut short, a second pass that carries on from the
/// last finished piece, and the join. The copy must hold every frame of the source exactly once, with
/// timestamps that never go backwards across the seam, and the sound encoded once from the source.
/// </summary>
public sealed class PreparedCopyFfmpegTests : IDisposable
{
    private const int Seconds = 40;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-prepared-ffmpeg", Guid.NewGuid().ToString("N"));

    public PreparedCopyFfmpegTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [FfmpegFact]
    public async Task A_copy_carried_on_after_an_interruption_holds_every_frame_once_with_its_sound()
    {
        var source = Path.Combine(_root, "source.mkv");
        await RunAsync("ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=24000/1001",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", Seconds.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast",
            "-c:a", "ac3", "-shortest", source);

        await PrepareAndCheckAsync(source);
    }

    /// <summary>
    /// A transport stream whose picture starts half a second after its sound, as a broadcast recording or a
    /// disc rip often does. The pieces are timed from the first picture and a seek counts from the file's
    /// start, so a pass that carries on must seek that much further, or it converts the seam twice.
    /// </summary>
    [FfmpegFact]
    public async Task A_copy_of_a_file_whose_picture_starts_after_its_sound_carries_on_without_repeating_frames()
    {
        var source = Path.Combine(_root, "source.ts");
        await RunAsync("ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-itsoffset", "0.5", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", Seconds.ToString(CultureInfo.InvariantCulture), "-map", "0:v", "-map", "1:a",
            "-c:v", "libx264", "-preset", "veryfast", "-bf", "3", "-c:a", "ac3", "-f", "mpegts", source);

        await PrepareAndCheckAsync(source);
    }

    private async Task PrepareAndCheckAsync(string source)
    {
        var store = new PreparedCopyStore(
            new PlaybackOptions { PreparedRoot = Path.Combine(_root, "prepared"), TranscodeRoot = Path.Combine(_root, "transcodes") },
            NullLogger<PreparedCopyStore>.Instance);
        var encoder = new FfmpegMediaEncoder(
            new FfmpegEncoderOptions(), new HardwareCapabilityProbeOptions(), NullLogger<FfmpegMediaEncoder>.Instance);
        var assembler = new FfmpegPreparedCopyAssembler(new FfmpegEncoderOptions(), NullLogger<FfmpegPreparedCopyAssembler>.Instance);
        var videoStart = await assembler.VideoStartAsync(source);
        var id = Guid.NewGuid();

        // First pass: the whole picture, then cut back to its first three pieces and part of a fourth, as a
        // pass the system stopped for memory would leave it.
        await PassAsync(encoder, store, id, source, start: 0, number: 0);
        CutRunTo(store, id, keep: 3);
        var kept = store.Commit(id);
        Assert.Equal(3, kept.Count);

        // As the processor does it: the kept picture, plus where the picture starts in the file.
        var resumeAt = Math.Round(kept.Sum(p => p.Seconds) + videoStart, 3);
        await PassAsync(encoder, store, id, source, start: resumeAt, number: 3);
        var pieces = store.Commit(id);
        Assert.True(pieces.Count > 3);
        var result = await assembler.AssembleAsync(
            new CopyAssembly(source, store.WriteJoinList(id, pieces)!, store.PartPath(id)!, AudioStreamIndex: 1,
                AudioBitrateKbps: 192, AudioChannels: null, videoStart),
            TimeSpan.FromMinutes(5));
        Assert.True(result.Succeeded, result.Diagnostics);
        Assert.NotNull(store.Finish(id));

        var copy = store.FilePath(id)!;
        var sourceFrames = await FramesAsync(source);
        Assert.Equal(sourceFrames, await FramesAsync(copy));
        Assert.Equal("h264\naac", (await RunAsync("ffprobe", "-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", copy)).Trim().ReplaceLineEndings("\n"));
        // The picture keeps its place against the sound: it starts as long after it as in the source.
        var copyStart = await StartGapAsync(copy);
        Assert.InRange(copyStart - await StartGapAsync(source), -0.05, 0.05);
        // Every frame of the test picture differs from the one before it. A seam that lost frames is filled by
        // repeating one, which keeps the count right and freezes the picture instead.
        var frozen = await RunAsync("ffmpeg", "-hide_banner", "-nostats", "-nostdin", "-i", copy, "-map", "0:v:0",
            "-vf", "freezedetect=noise=0.0001:duration=0.2", "-f", "null", "-");
        Assert.DoesNotContain("freeze_start", frozen, StringComparison.Ordinal);
        // Decoding the whole copy says nothing about timestamps going backwards at the seam.
        var decode = await RunAsync("ffmpeg", "-hide_banner", "-loglevel", "warning", "-nostdin", "-i", copy, "-f", "null", "-");
        Assert.DoesNotContain("monoton", decode, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task PassAsync(
        IMediaEncoder encoder, PreparedCopyStore store, Guid id, string source, double start, int number)
    {
        var request = new TranscodeRequest(
            source, store.PreparePass(id)!,
            "libx264", "aac", EncoderBackend.Software, false, null, null, MaxHeight: 480, StartSeconds: start)
        {
            VideoOnly = true,
            Background = true,
            SegmentStartNumber = number,
            TimestampOffsetSeconds = PreparedCopyProcessor.TimestampBase + start,
        };
        var output = await encoder.StartHlsAsync(request);
        await using var process = output.Process;
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!process.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        Assert.True(process.HasExited, "FFmpeg did not finish the pass in time.");
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Rewrites a finished pass's playlist to list only its first pieces, as one stopped part way would.</summary>
    private static void CutRunTo(PreparedCopyStore store, Guid id, int keep)
    {
        var manifest = Path.Combine(store.PassPath(id)!, FfmpegCommand.ManifestName);
        var lines = File.ReadAllLines(manifest);
        var cut = new List<string>();
        var listed = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("#EXTINF", StringComparison.Ordinal))
            {
                if (listed == keep)
                {
                    break;
                }

                cut.Add(lines[i]);
                cut.Add(lines[++i]);
                listed++;
            }
            else if (listed == 0)
            {
                cut.Add(lines[i]);
            }
        }

        File.WriteAllLines(manifest, cut);
    }

    private static async Task<int> FramesAsync(string path) =>
        // A transport stream lists its streams twice, under its program as well: the first line is the stream.
        int.Parse(
            (await RunAsync("ffprobe", "-v", "error", "-select_streams", "v:0", "-count_frames",
                "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0],
            CultureInfo.InvariantCulture);

    /// <summary>How long after its sound a file's picture starts, from each stream's own start time.</summary>
    private static async Task<double> StartGapAsync(string path)
    {
        var starts = (await RunAsync("ffprobe", "-v", "error", "-show_entries", "stream=codec_type,start_time", "-of", "csv=p=0", path))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(','))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0])
            .ToDictionary(group => group.Key, group => double.Parse(group.First()[1], CultureInfo.InvariantCulture));
        return starts["video"] - starts["audio"];
    }

    private static async Task<string> RunAsync(string binary, params string[] arguments)
    {
        var start = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);
        return await output + await error;
    }
}
