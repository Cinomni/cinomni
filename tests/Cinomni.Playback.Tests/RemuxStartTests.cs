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

        Assert.NotNull(keyframe);
        Assert.Null(keyframe.StoredAtSeconds); // FFmpeg finds it by itself
        var at = keyframe.Seconds;
        Assert.InRange(at, 23.5, 24.6);
        var output = Path.Combine(_root, "out");
        Directory.CreateDirectory(output);
        var request = new TranscodeRequest(source, output, "copy", "copy", EncoderBackend.Software, false, 1, null, StartSeconds: at)
        {
            Fmp4Segments = segments == "m4s",
            CopiedVideo = "h264",
        };
        await RunAsync("ffmpeg", [.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var manifest = Path.Combine(output, FfmpegCommand.ManifestName);
        Assert.Equal(
            await FirstFrameAsync("-ss", (at - 0.01).ToString("0.###", CultureInfo.InvariantCulture), "-i", source),
            await FirstFrameAsync("-i", manifest));
    }

    /// <summary>
    /// In a film with open groups of pictures only the first keyframe is one a decoder can always begin at,
    /// and what it needs to begin was written to the stream only there.
    /// </summary>
    [FfmpegTheory]
    [InlineData("mkv", 20)]
    [InlineData("mp4", 20)]
    [InlineData("ts", 0)] // stored the way the stream is, and never begun anywhere but at its start
    public async Task A_film_with_open_groups_of_pictures_can_be_decoded_from_where_the_stream_begins(string container, int start)
    {
        var source = Path.Combine(_root, "open." + container);
        await RunAsync("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-t", "40", "-c:v", "libx264",
            "-x264opts", "open-gop=1:keyint=48:min-keyint=48:bframes=3", "-pix_fmt", "yuv420p", source);
        var output = Path.Combine(_root, "open-out");
        Directory.CreateDirectory(output);
        var request = new TranscodeRequest(source, output, "copy", "copy", EncoderBackend.Software, false, null, null, StartSeconds: start)
        {
            CopiedVideo = "h264",
        };
        await RunAsync("ffmpeg", [.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var frames = await RunAsync(
            "ffmpeg", "-v", "quiet", "-i", Path.Combine(output, FfmpegCommand.ManifestName), "-map", "0:v:0", "-f", "framemd5", "-");

        // A browser stops with an error at a frame shown before the keyframe the stream begins with: it
        // refers to pictures that are not there. FFmpeg only conceals it, so it is looked for by its time.
        var times = (await RunAsync(
                "ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0",
                Path.Combine(output, "seg_000.ts")))
            .Split('\n').Select(line => line.Trim(',', ' ', '\r')).Where(line => line.Length > 0)
            .Select(line => double.Parse(line, CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(times[0], times.Min());

        // Forty seconds at 24 a second from there on, less the few that depended on the group before.
        var expected = (40 - start) * 24;
        Assert.InRange(frames.Split('\n').Count(line => line.Length > 0 && line[0] != '#'), expected - 20, expected + 5);
    }

    /// <summary>
    /// The picture is copied from a keyframe and the sound decoded from a point of its own, so each could
    /// begin somewhere else. Every ten seconds the source turns white and beeps at once; the stream must too.
    /// </summary>
    [FfmpegTheory]
    [InlineData("libx264", false)]
    [InlineData("libsvtav1", true)]
    public async Task Converted_sound_stays_with_the_copied_picture(string encoder, bool fragmented)
    {
        var source = Path.Combine(_root, "marks.mkv");
        await RunAsync("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "color=c=black:size=320x180:rate=24,drawbox=c=white:t=fill:enable='lt(mod(t,10),0.5)'",
            "-f", "lavfi", "-i", "aevalsrc='if(lt(mod(t,10),0.5),0.8*sin(2*PI*1000*t),0)':s=48000",
            "-t", "60", "-c:v", encoder, "-g", "96", "-pix_fmt", "yuv420p", "-c:a", "flac", source);
        var keyframe = await new FfprobeKeyframeLocator(new FfmpegEncoderOptions(), NullLogger<FfprobeKeyframeLocator>.Instance)
            .BeforeAsync(source, 27);
        Assert.NotNull(keyframe);
        var at = keyframe.Seconds;
        var output = Path.Combine(_root, "marks");
        Directory.CreateDirectory(output);
        var request = new TranscodeRequest(source, output, "copy", "aac", EncoderBackend.Software, false, 1, null, StartSeconds: at)
        {
            Fmp4Segments = fragmented,
            CopiedVideo = fragmented ? "av1" : "h264",
        };
        await RunAsync("ffmpeg", [.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var seen = await DetectAsync(Path.Combine(output, FfmpegCommand.ManifestName));

        // The mark at 30 seconds of the file, in the stream's own time.
        Assert.InRange(seen.Picture, 30 - at - 0.25, 30 - at + 0.25);
        Assert.InRange(seen.Sound - seen.Picture, -0.12, 0.12);
    }

    /// <summary>When the first white picture and the first beep of a stream come, from its first timestamp.</summary>
    private static async Task<(double Picture, double Sound)> DetectAsync(string manifest)
    {
        var start = double.Parse(
            (await RunAsync("ffprobe", "-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", manifest)).Trim(),
            CultureInfo.InvariantCulture);
        var log = await LogAsync("ffmpeg", "-hide_banner", "-nostdin", "-copyts", "-i", manifest,
            "-vf", "blackdetect=d=1:pix_th=0.2", "-af", "silencedetect=n=-30dB:d=1", "-f", "null", "-");
        return (After("black_end:") - start, After("silence_end: ") - start);

        double After(string mark)
        {
            var from = log.IndexOf(mark, StringComparison.Ordinal) + mark.Length;
            Assert.True(from > mark.Length, $"No '{mark}' in the log.");
            return double.Parse(log[from..].Split(' ', '\n')[0], CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// A recording has no index of its keyframes and its clock starts anywhere. The answer is still counted from
    /// the start of the file, and says when the keyframe is read as well as when it is shown.
    /// </summary>
    [FfmpegTheory]
    [InlineData(3.5, 0)]
    [InlineData(12, 10)]
    [InlineData(39.9, 30)]
    public async Task A_recording_whose_clock_does_not_start_at_zero_is_answered_from_the_frames_before_the_place(double place, double expected)
    {
        var source = Path.Combine(_root, "recording.ts");
        await RunAsync("ffmpeg", "-v", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-t", "45", "-c:v", "libx264", "-preset", "veryfast",
            "-g", "250", "-keyint_min", "250", "-sc_threshold", "0", "-bf", "3", "-pix_fmt", "yuv420p",
            "-output_ts_offset", "3600", source);

        var keyframe = await new FfprobeKeyframeLocator(new FfmpegEncoderOptions(), NullLogger<FfprobeKeyframeLocator>.Instance)
            .BeforeAsync(source, place);

        Assert.NotNull(keyframe);
        Assert.Equal(expected, keyframe.Seconds, tolerance: 0.001);
        Assert.InRange(keyframe.Seconds - Assert.NotNull(keyframe.StoredAtSeconds), 0, 0.2);
    }

    [Fact]
    public void The_keyframe_of_a_stretch_is_the_last_one_shown_by_the_place()
    {
        const string frames = """
            {"packets":[
              {"pts_time":"3608.1","dts_time":"3608.0","flags":"K__"},
              {"pts_time":"3610.1","dts_time":"3610.0","flags":"K__"},
              {"pts_time":"3610.3","dts_time":"3610.04","flags":"___"},
              {"dts_time":"3610.08","flags":"K__"},
              {"pts_time":"3612.1","dts_time":"3612.0","flags":"K__"}]}
            """;

        var keyframe = FfprobeKeyframeLocator.LastKeyframe(frames, start: 3600, seconds: 11.5);

        Assert.NotNull(keyframe);
        Assert.Equal(10.1, keyframe.Seconds, precision: 3);
        Assert.Equal(10, keyframe.StoredAtSeconds!.Value, precision: 3);
        Assert.Null(FfprobeKeyframeLocator.LastKeyframe(frames, start: 3600, seconds: 8));
        Assert.Null(FfprobeKeyframeLocator.LastKeyframe("{}", start: 3600, seconds: 8));
    }

    [Theory]
    [InlineData("""{"packets":[],"format":{"format_name":"mpegts","start_time":"3601.4"}}""", 3601.4)]
    [InlineData("""{"packets":[],"format":{"format_name":"mpeg","start_time":"0.5"}}""", 0.5)]
    [InlineData("""{"packets":[],"format":{"format_name":"matroska,webm","start_time":"3601.4"}}""", null)]
    [InlineData("""{"packets":[],"format":{"format_name":"mpegts"}}""", null)]
    [InlineData("""{"packets":[]}""", null)]
    public void Only_a_file_with_no_index_is_read_back_from_the_place(string json, double? start) =>
        Assert.Equal(start, FfprobeKeyframeLocator.StartWithoutIndex(json));

    [Theory]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{"start_time":"0.000000"}}""", 24.024)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{"start_time":"0.024000"}}""", 24.0)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"___"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"27.29","flags":"K__"}],"format":{"start_time":"-0.021000"}}""", 27.311)]
    [InlineData("""{"packets":[{"pts_time":"28.028","flags":"K__"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"N/A","flags":"K__"}],"format":{"start_time":"0.000000"}}""", null)]
    [InlineData("""{"packets":[{"pts_time":"24.024","flags":"K__"}],"format":{}}""", null)]
    [InlineData("""{"packets":[],"format":{"start_time":"0.000000"}}""", null)]
    public void Anything_but_a_keyframe_before_the_place_is_no_answer(string json, double? expected)
    {
        var keyframe = FfprobeKeyframeLocator.Parse(json, 27.3);

        Assert.Equal(expected, keyframe is null ? null : Math.Round(keyframe.Seconds, 3));
    }

    private static async Task<string> FirstFrameAsync(params string[] input)
    {
        var output = await RunAsync("ffmpeg", ["-v", "error", "-nostdin", .. input, "-map", "0:v:0", "-frames:v", "1", "-f", "framemd5", "-"]);
        return output.Split('\n').Last(line => line.Length > 0 && line[0] != '#').Split(',')[^1].Trim();
    }

    private static async Task<string> RunAsync(string binary, params string[] arguments) =>
        (await ExecuteAsync(binary, arguments)).Output;

    private static async Task<string> LogAsync(string binary, params string[] arguments) =>
        (await ExecuteAsync(binary, arguments)).Log;

    private static async Task<(string Output, string Log)> ExecuteAsync(string binary, string[] arguments)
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
        return (await stdout, await stderr);
    }
}

/// <summary>A theory that needs FFmpeg and ffprobe, on the terms of <see cref="FfmpegFactAttribute"/>.</summary>
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute() => Skip = new FfmpegFactAttribute().Skip;
}
