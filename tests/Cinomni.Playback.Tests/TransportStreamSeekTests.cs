using System.Diagnostics;
using System.Globalization;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Jumping into a file that has no index of its keyframes (a transport stream, an MPEG program stream),
/// against the real binaries. Every picture of the source carries its own number and every second of its
/// sound a pitch of its own, so what the stream shows and plays at the viewer's place can be read back and
/// compared with the place that was asked for. The keyframes are ten seconds apart, the longest distance the
/// common encoders use by default, and most of the files' clocks start at an hour, as a recording's do.
/// </summary>
public sealed class TransportStreamSeekTests : IAsyncLifetime
{
    private const int FramesPerSecond = 25;
    private const int KeyframeSeconds = 10;
    private const int SourceSeconds = 72;
    private const int Digits = 12;
    private const string RecordingClock = "3600";

    /// <summary>Just before a keyframe, back to just after one, and back into the first group of the file.</summary>
    private static readonly double[] Places = [39.6, 31.0, 3.0];

    private static readonly ClientCapability NeedsConversion = new(["mp4"], ["vp9"], ["aac"], MaxHeight: null);

    private static readonly ClientCapability PlaysTheVideo = new(["mp4"], ["h264", "hevc"], ["aac"], MaxHeight: null);

    private readonly FakeMediaEncoder _encoder = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-ts-seek", Guid.NewGuid().ToString("N"));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_ts_seek", _encoder, services =>
        {
            services.AddSingleton(new FfmpegEncoderOptions());
            services.AddSingleton<IKeyframeLocator, FfprobeKeyframeLocator>();
        });
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [FfmpegTheory]
    [InlineData("h264", "ts", RecordingClock)]
    [InlineData("h264-open", "ts", RecordingClock)]
    [InlineData("h264", "ts", null)]
    [InlineData("hevc-open", "ts", RecordingClock)]
    [InlineData("mpeg2video", "ts", RecordingClock)]
    [InlineData("mpeg2video", "mpg", null)]
    public async Task A_conversion_shows_moving_pictures_from_the_place_the_viewer_jumped_to(string video, string extension, string? clock)
    {
        var source = await GenerateAsync(video, extension, clock);
        var asset = await RegisterAsync(source, video.Split('-')[0]);

        foreach (var place in Places)
        {
            var stream = await JumpAsync(asset, place, NeedsConversion);

            Assert.Equal(PlaybackMethod.Transcode, stream.Method);
            Assert.Equal(place, stream.Offset, precision: 3);
            AssertPlaysFrom(place, stream);
        }
    }

    [FfmpegTheory]
    [InlineData("h264", RecordingClock)]
    [InlineData("h264-open", null)]
    [InlineData("hevc", RecordingClock)]
    public async Task A_repackage_starts_at_the_keyframe_before_the_place_and_not_at_the_start_of_the_film(string video, string? clock)
    {
        var source = await GenerateAsync(video, "ts", clock);
        var asset = await RegisterAsync(source, video.Split('-')[0]);

        foreach (var place in Places)
        {
            var stream = await JumpAsync(asset, place, PlaysTheVideo);

            Assert.Equal(PlaybackMethod.Remux, stream.Method);
            // A copied picture can only begin with a keyframe, so this is as close as it gets.
            Assert.InRange(stream.Offset, Math.Max(0, place - KeyframeSeconds - 0.5), place);
            AssertPlaysFrom(place, stream);
        }
    }

    /// <summary>
    /// A disc rip or a recording often starts with one sound a moment before the rest. When the viewer has
    /// chosen another, no part of the stream uses the one that starts the file, and the file's clock is still
    /// the one the place is counted on.
    /// </summary>
    [FfmpegTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_place_is_the_same_when_the_sound_that_starts_the_file_is_not_the_one_playing(bool converts)
    {
        const double late = 1.5;
        var source = Path.Combine(_root, "late.ts");
        await RunAsync(
            "ffmpeg", "-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", $"sine=d={SourceSeconds}",
            "-itsoffset", "1.5", "-f", "lavfi", "-i", Pictures, "-itsoffset", "1.5", "-f", "lavfi", "-i", Sound,
            "-map", "0:a", "-map", "1:v", "-map", "2:a", "-c:v", "libx264", "-preset", "veryfast",
            "-x264opts", X264(open: false), "-pix_fmt", "yuv420p", "-c:a", "ac3", "-output_ts_offset", RecordingClock, source);
        var asset = await RegisterAsync(source, "h264", videoIndex: 1, firstSound: 0, secondSound: 2);

        foreach (var place in Places)
        {
            var stream = await JumpAsync(asset, place, converts ? NeedsConversion : PlaysTheVideo, audio: 2);

            // The pictures are numbered from the moment they start.
            AssertPlaysFrom(place, stream, late);
        }
    }

    private static void AssertPlaysFrom(double place, Played stream, double picturesStartAt = 0)
    {
        var at = place - stream.Offset;
        var shown = stream.Pictures.Last(picture => picture.Time <= at + 0.001 || picture == stream.Pictures[0]);
        var because = $"asked for {place}, stream from {stream.Offset}: ";

        Assert.True(
            Math.Abs((double)shown.Number / FramesPerSecond + picturesStartAt - place) <= 0.12,
            $"{because}the picture there is from {(double)shown.Number / FramesPerSecond + picturesStartAt:0.00}.");

        // From the place on the picture moves: no frame held while the sound goes on.
        var next = stream.Pictures.Where(picture => picture.Time >= at - 0.001 && picture.Time <= at + KeyframeSeconds + 2).ToList();
        var held = next.GroupBy(picture => picture.Number).Max(group => group.Count());
        Assert.True(held <= 3, $"{because}one picture was held for {(double)held / FramesPerSecond:0.00} s.");
        Assert.InRange(next.Count, (KeyframeSeconds * FramesPerSecond) - 5, (KeyframeSeconds + 3) * FramesPerSecond);

        // And the sound is the one of that picture.
        var times = stream.Pictures.GroupBy(picture => picture.Number).ToDictionary(group => group.Key, group => group.First().Time);
        var pairs = stream.Beeps
            .Where(beep => beep.Time > 0.1 && times.ContainsKey(beep.Second * FramesPerSecond))
            .Select(beep => beep.Time - times[beep.Second * FramesPerSecond]).ToList();
        Assert.True(pairs.Count > 10, $"{because}only {pairs.Count} seconds of sound were recognised.");
        Assert.True(
            pairs.All(apart => Math.Abs(apart) <= 0.06),
            $"{because}sound and picture are {pairs.MaxBy(Math.Abs):0.000} s apart.");
    }

    /// <summary>What the player gets for a jump: the ticket of the session, and the stream FFmpeg makes of its request.</summary>
    private async Task<Played> JumpAsync(Guid asset, double place, ClientCapability capability, int? audio = null)
    {
        _encoder.Requests.Clear();
        PlaybackTicket ticket;
        var viewer = new Viewer(Guid.NewGuid(), IsAdministrator: false);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>();
            var result = await commands.RequestPlaybackAsync(
                viewer, asset, capability,
                new PlaybackPreferences(AudioStreamIndex: audio, StartPositionTicks: TimeSpan.FromSeconds(place).Ticks));
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
            ticket = result.Value;
            await commands.StopPlaybackAsync(viewer.UserId, ticket.SessionId);
        }

        var output = Path.Combine(_root, "out");
        if (Directory.Exists(output))
        {
            Directory.Delete(output, recursive: true);
        }

        Directory.CreateDirectory(output);
        var request = Assert.Single(_encoder.Requests) with { OutputDirectory = output };
        await RunAsync("ffmpeg", [.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var manifest = Path.Combine(output, FfmpegCommand.ManifestName);
        return new Played(
            ticket.Method, TimeSpan.FromTicks(ticket.Media!.StreamOffsetTicks).TotalSeconds,
            await PicturesAsync(manifest), await BeepsAsync(manifest));
    }

    private sealed record Played(
        PlaybackMethod Method, double Offset, IReadOnlyList<(double Time, int Number)> Pictures, IReadOnlyList<(double Time, int Second)> Beeps);

    // -- the source: numbered pictures, and seconds told apart by pitch ---------------------------

    /// <summary>The number of each picture written across its top, one white or black square per binary digit.</summary>
    private static string Pictures =>
        $"color=c=black:size=320x180:rate={FramesPerSecond}:duration={SourceSeconds},"
        + string.Join(',', Enumerable.Range(0, Digits).Select(digit =>
            $"drawbox=x={digit * 20}:y=0:w=20:h=40:c=white:t=fill:enable='mod(floor(n/{1 << digit}),2)'"));

    /// <summary>A tone in the first half of every second, 50 Hz higher than in the second before.</summary>
    private static string Sound =>
        $"aevalsrc='if(lt(mod(t,1),0.5),0.7*sin(2*PI*(300+50*floor(t))*t),0)':sample_rate=48000:duration={SourceSeconds}";

    private static string X264(bool open) =>
        $"open-gop={(open ? 1 : 0)}:keyint=250:min-keyint=250:scenecut=0:bframes=3";

    private async Task<string> GenerateAsync(string video, string extension, string? clock)
    {
        var path = Path.Combine(_root, "source." + extension);
        var open = video.EndsWith("-open", StringComparison.Ordinal);
        string[] encoder = video.Split('-')[0] switch
        {
            "h264" => ["-c:v", "libx264", "-preset", "veryfast", "-x264opts", X264(open)],
            "hevc" =>
            [
                "-c:v", "libx265", "-preset", "ultrafast", "-x265-params",
                $"open-gop={(open ? 1 : 0)}:keyint=250:min-keyint=250:scenecut=0:bframes=3:log-level=error",
            ],
            _ => ["-c:v", "mpeg2video", "-b:v", "2M", "-g", "250", "-bf", "2", "-sc_threshold", "1000000000"],
        };
        string[] offset = clock is null ? [] : ["-output_ts_offset", clock];
        await RunAsync(
            "ffmpeg",
            [
                "-v", "error", "-nostdin", "-y", "-f", "lavfi", "-i", Pictures, "-f", "lavfi", "-i", Sound,
                .. encoder, "-pix_fmt", "yuv420p", "-c:a", extension == "mpg" ? "mp2" : "ac3", .. offset, path,
            ]);
        return path;
    }

    // -- reading it back ----------------------------------------------------------------------

    private static async Task<IReadOnlyList<(double Time, int Number)>> PicturesAsync(string manifest)
    {
        var start = await StartOfAsync(manifest);
        var times = (await RunAsync(
                "ffprobe", "-v", "quiet", "-select_streams", "v:0", "-show_entries", "frame=pts_time", "-of", "csv=p=0", manifest)).Text
            .Split('\n').Select(line => line.Trim(',', ' ', '\r')).Where(line => line.Length > 0)
            .Select(line => double.Parse(line, CultureInfo.InvariantCulture) - start).ToList();
        var raw = (await RunAsync(
            "ffmpeg", "-v", "quiet", "-nostdin", "-i", manifest, "-map", "0:v:0",
            "-vf", $"crop={Digits * 20}:40:0:0,scale={Digits}:1:flags=area,format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-")).Bytes;

        return [.. times.Take(raw.Length / Digits).Select((time, index) =>
            (time, Enumerable.Range(0, Digits).Sum(digit => raw[(index * Digits) + digit] > 128 ? 1 << digit : 0)))];
    }

    private static async Task<IReadOnlyList<(double Time, int Second)>> BeepsAsync(string manifest)
    {
        const int rate = 8000;
        const int window = rate / 200;
        var raw = (await RunAsync(
            "ffmpeg", "-v", "quiet", "-nostdin", "-i", manifest, "-map", "0:a:0", "-ac", "1", "-ar", "8000",
            "-af", "aresample=async=1:first_pts=0", "-f", "s16le", "-")).Bytes;
        var samples = new short[raw.Length / 2];
        Buffer.BlockCopy(raw, 0, samples, 0, samples.Length * 2);
        var loud = samples.Chunk(window).Select(part => part.Max(sample => Math.Abs((int)sample)) > 3000).ToArray();

        var beeps = new List<(double, int)>();
        for (var at = 1; at < loud.Length; at++)
        {
            // A tone begins after a silence and is judged by the 0.4 s that follow.
            if (!loud[at] || loud[Math.Max(0, at - 20)..at].Contains(true) || (at + 85) * window > samples.Length)
            {
                continue;
            }

            var tone = samples.AsSpan((at + 5) * window, 80 * window);
            var crossings = 0;
            for (var i = 1; i < tone.Length; i++)
            {
                crossings += (tone[i - 1] < 0) == (tone[i] < 0) ? 0 : 1;
            }

            var pitch = crossings / 2.0 / (tone.Length / (double)rate);
            beeps.Add(((double)at * window / rate, (int)Math.Round((pitch - 300) / 50)));
        }

        return beeps;
    }

    private static async Task<double> StartOfAsync(string manifest) =>
        double.Parse(
            (await RunAsync("ffprobe", "-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", manifest)).Text.Trim(),
            CultureInfo.InvariantCulture);

    private async Task<Guid> RegisterAsync(
        string path, string videoCodec, int videoIndex = 0, int firstSound = 1, int? secondSound = null)
    {
        var streams = new List<MediaStreamInput>
        {
            new(videoIndex, MediaStreamType.Video, videoCodec, null, null, 320, 180, null, VideoRangeType.Sdr, true, false),
            new(firstSound, MediaStreamType.Audio, "ac3", "eng", 1, null, null, null, null, true, false),
        };
        if (secondSound is { } index)
        {
            streams.Add(new(index, MediaStreamType.Audio, "ac3", "spa", 1, null, null, null, null, false, false));
        }

        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Recording", 2024, []);
        var assetId = Uuid7.New();
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId, work.Value.Value, TargetIds: [Uuid7.New()], FullPath: path, Size: new FileInfo(path).Length,
            Container: "mpegts", Streams: streams, DurationSeconds: SourceSeconds));
        return assetId;
    }

    private static async Task<(string Text, byte[] Bytes)> RunAsync(string binary, params string[] arguments)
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
        using var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stdout;
        Assert.True(process.ExitCode == 0, await stderr);
        var bytes = output.ToArray();
        return (System.Text.Encoding.UTF8.GetString(bytes), bytes);
    }
}
