using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Playback.Tests;

/// <summary>A fact whose stand-in for FFmpeg is a shell script. Skipped on Windows, which has no such shell.</summary>
public sealed class ShellFactAttribute : FactAttribute
{
    public ShellFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Needs a POSIX shell.";
        }
    }
}

/// <summary>The same for a theory.</summary>
public sealed class ShellTheoryAttribute : TheoryAttribute
{
    public ShellTheoryAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Needs a POSIX shell.";
        }
    }
}

/// <summary>
/// When a stream is handed to its viewer. Given out as soon as its first segment existed, the film played to the
/// end of it and stood still until the player had read the playlist again: up to ten seconds in a repackaged
/// stream, which starts at the keyframe before the viewer's place, and as long as that one answer took in a
/// conversion, 3.6 seconds from a busy server that had written the next segments long before.
/// </summary>
public sealed class StreamHeadStartTests : IDisposable
{
    private const string OneSegment = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXTINF:10.000000,\nseg_000.ts\n";
    private const string ThreeSegments = OneSegment + "#EXTINF:10.000000,\nseg_001.ts\n#EXTINF:10.000000,\nseg_002.ts\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-head-start", Guid.NewGuid().ToString("N"));

    public StreamHeadStartTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [ShellFact]
    public async Task A_repackaged_stream_is_handed_over_once_it_reaches_past_the_viewers_place()
    {
        var output = await StartAsync(copiedVideo: "h264", viewerAt: 5, thenWrites: ThreeSegments);

        Assert.Equal(ThreeSegments, await File.ReadAllTextAsync(output.ManifestPath));
        await output.Process.DisposeAsync();
    }

    [ShellTheory]
    [InlineData("h264")]
    [InlineData(null)]
    public async Task A_stream_that_starts_at_the_viewers_place_is_handed_over_with_more_than_one_segment(string? copiedVideo)
    {
        var output = await StartAsync(copiedVideo, viewerAt: 0, thenWrites: ThreeSegments);

        Assert.Equal(ThreeSegments, await File.ReadAllTextAsync(output.ManifestPath));
        await output.Process.DisposeAsync();
    }

    [ShellTheory]
    [InlineData("h264")]
    [InlineData(null)]
    public async Task A_server_too_slow_to_get_there_does_not_keep_the_viewer_waiting(string? copiedVideo)
    {
        var output = await StartAsync(copiedVideo, viewerAt: 5, thenWrites: OneSegment).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OneSegment, await File.ReadAllTextAsync(output.ManifestPath));
        await output.Process.DisposeAsync();
    }

    [Theory]
    [InlineData(OneSegment, 0, false)] // it ends just when the playlist is asked for again, not when that is answered
    [InlineData(OneSegment, 5, false)]
    [InlineData(ThreeSegments, 0, true)]
    [InlineData(ThreeSegments, 5, true)]
    [InlineData(ThreeSegments, 15.9, true)]
    [InlineData(ThreeSegments, 16.1, false)]
    [InlineData(ThreeSegments, 20.5, false)]
    [InlineData(OneSegment + "#EXT-X-ENDLIST\n", 9, true)]
    [InlineData("#EXTM3U\n#EXTINF:10,\nseg_000.ts\n", 0, false)]
    [InlineData("", 0, false)]
    public void A_playlist_reaches_past_a_place_when_the_longest_segment_and_a_slow_answer_fit_after_it(string playlist, double place, bool reaches) =>
        Assert.Equal(reaches, HlsPlaylist.ReachesPast(playlist, place));

    /// <summary>Starts a stream made by a script that writes one segment, and what is given half a second later.</summary>
    private async Task<TranscodeOutput> StartAsync(string? copiedVideo, double viewerAt, string thenWrites)
    {
        var binary = Path.Combine(_root, "ffmpeg.sh");
        await File.WriteAllTextAsync(
            binary,
            $"""
            #!/bin/sh
            for manifest; do :; done
            printf '{Escaped(OneSegment)}' > "$manifest"
            sleep 0.5 2>/dev/null
            printf '{Escaped(thenWrites)}' > "$manifest.tmp" && mv "$manifest.tmp" "$manifest"
            sleep 60 2>/dev/null
            """.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var encoder = new FfmpegMediaEncoder(
            new FfmpegEncoderOptions { BinaryPath = binary }, new HardwareCapabilityProbeOptions(), NullLogger<FfmpegMediaEncoder>.Instance);
        return await encoder.StartHlsAsync(new TranscodeRequest(
            "/lib/film.mkv", Path.Combine(_root, "out"), copiedVideo is null ? "libx264" : "copy", "copy", EncoderBackend.Software,
            AccelerateDecode: false, AudioStreamIndex: null, SubtitleStreamIndex: null)
        {
            CopiedVideo = copiedVideo,
            ViewerAtSeconds = viewerAt,
        });
    }

    private static string Escaped(string text) => text.Replace("\n", "\\n", StringComparison.Ordinal);
}
