using System.Diagnostics;
using System.Globalization;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Where a repackaged stream begins, against the real binaries: the first picture it holds has to be the
/// very keyframe the player is told the stream starts at. Off by one keyframe, every position, resume
/// point and subtitle cue would be wrong by seconds with nothing to show for it.
/// </summary>
public sealed class RemuxStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-remux-start", Guid.NewGuid().ToString("N"));

    public RemuxStartTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [FfmpegTheory]
    [InlineData("mkv", "ts")]
    [InlineData("mp4", "ts")]
    [InlineData("mkv", "m4s")]
    public async Task The_stream_begins_with_the_keyframe_it_is_said_to_begin_with(string container, string segments)
    {
        // A keyframe every four seconds, and frames stored out of order, as nearly every film has them.
        var source = Path.Combine(_root, "source." + container);
        await RunAsync("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24000/1001", "-f", "lavfi", "-i", "sine=frequency=440",
            "-t", "40", "-c:v", "libx264", "-preset", "veryfast", "-g", "96", "-keyint_min", "96", "-sc_threshold", "0",
            "-bf", "3", "-pix_fmt", "yuv420p", "-c:a", "aac", source);

        var keyframe = await new FfprobeKeyframeLocator(new FfmpegEncoderOptions(), NullLogger<FfprobeKeyframeLocator>.Instance)
            .BeforeAsync(source, 27.3);

        var at = Assert.NotNull(keyframe);
        Assert.InRange(at, 23.5, 24.6);
        var output = Path.Combine(_root, "out");
        Directory.CreateDirectory(output);
        var request = new TranscodeRequest(source, output, "copy", "copy", EncoderBackend.Software, false, 1, null, StartSeconds: at)
        {
            Fmp4Segments = segments == "m4s",
        };
        await RunAsync("ffmpeg", [.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var manifest = Path.Combine(output, FfmpegCommand.ManifestName);
        Assert.Equal(
            await FirstFrameAsync("-ss", (at - 0.01).ToString("0.###", CultureInfo.InvariantCulture), "-i", source),
            await FirstFrameAsync("-i", manifest));
    }

    [FfmpegFact]
    public async Task A_recording_whose_clock_does_not_start_at_zero_is_not_answered_for()
    {
        var source = Path.Combine(_root, "recording.ts");
        await RunAsync("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-t", "20", "-c:v", "libx264", "-preset", "ultrafast",
            "-output_ts_offset", "3600", source);

        Assert.Null(await new FfprobeKeyframeLocator(new FfmpegEncoderOptions(), NullLogger<FfprobeKeyframeLocator>.Instance)
            .BeforeAsync(source, 12));
    }

    [Theory]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{"start_time":"0.000000"}}""", 24.024)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{"start_time":"0.024000"}}""", 24.0)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"___"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"28.028","flags":"K__"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"N/A","flags":"K__"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{}}""", null)]
    [InlineData("""{"packets":[],"format":{"start_time":"0.000000"}}""", null)]
    public void Anything_but_a_keyframe_before_the_place_is_no_answer(string json, double? expected)
    {
        var keyframe = FfprobeKeyframeLocator.Parse(json, 27.3);

        Assert.Equal(expected, keyframe is { } value ? Math.Round(value, 3) : null);
    }

    private static async Task<string> FirstFrameAsync(params string[] input)
    {
        var output = await RunAsync("ffmpeg", ["-v", "error", "-nostdin", .. input, "-map", "0:v:0", "-frames:v", "1", "-f", "framemd5", "-"]);
        return output.Split('\n').Last(line => line.Length > 0 && line[0] != '#').Split(',')[^1].Trim();
    }

    private static async Task<string> RunAsync(string binary, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return await stdout;
    }
}

/// <summary>A theory that needs FFmpeg and ffprobe, on the terms of <see cref="FfmpegFactAttribute"/>.</summary>
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute() => Skip = new FfmpegFactAttribute().Skip;
}
