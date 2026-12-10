using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// What FFmpeg's cropdetect reports comes from a process fed a file nobody vetted, so the reading is
/// strict: it reads only the metadata lines FFmpeg prints to stdout (never stderr, which quotes the
/// path), digits only, inside the frame, and the last whole frame of a sample wins.
/// </summary>
public sealed class CropDetectTests
{
    private const int Width = 3840;
    private const int Height = 2160;

    // Real output, from a 2.39:1 film encoded as 3840x2160 with its bars in the picture.
    private const string RealFrame =
        "frame:2    pts:12888   pts_time:12.888\n"
        + "lavfi.cropdetect.x1=0\nlavfi.cropdetect.x2=3839\nlavfi.cropdetect.y1=276\nlavfi.cropdetect.y2=1882\n"
        + "lavfi.cropdetect.w=3840\nlavfi.cropdetect.h=1606\nlavfi.cropdetect.x=0\nlavfi.cropdetect.y=276\n"
        + "lavfi.cropdetect.limit=24.000000\n";

    [Fact]
    public void A_frame_s_metadata_gives_its_rectangle()
    {
        var scanner = new CropMetadataScanner(Width, Height);

        scanner.Append(RealFrame);
        scanner.Complete();

        Assert.Equal(new PixelRect(0, 276, 3840, 1606), scanner.Last);
    }

    [Fact]
    public void The_last_whole_frame_of_a_sample_wins_even_across_reads()
    {
        var scanner = new CropMetadataScanner(Width, Height);

        scanner.Append("frame:0    pts:0   pts_time:0\nlavfi.cropdetect.w=3840\nlavfi.cropdetect.h=1200\n");
        scanner.Append("lavfi.cropdetect.x=0\nlavfi.cropdetect.y=480\nframe:1    pts:1   pts_time:1\nlavfi.cropdetect.w=38");
        scanner.Append("40\nlavfi.cropdetect.h=1606\nlavfi.cropdetect.x=0\r\nlavfi.cropdetect.y=276");
        scanner.Complete();

        Assert.Equal(new PixelRect(0, 276, 3840, 1606), scanner.Last);
    }

    [Theory]
    // An all-black frame: FFmpeg reports an inverted, negative rectangle.
    [InlineData("-3824", "-2144", "3832", "2152")]
    // Larger than the frame, or reaching past its edge.
    [InlineData("3842", "1606", "0", "276")]
    [InlineData("3840", "1606", "0", "600")]
    [InlineData("0", "1606", "0", "276")]
    // Not a whole number, or one too long to be a frame's.
    [InlineData("3840.5", "1606", "0", "276")]
    [InlineData("3840", "1606", "0", "2760000")]
    [InlineData("3840", "1606", "0", "27 6")]
    public void A_frame_whose_rectangle_is_not_inside_the_picture_is_not_read(string w, string h, string x, string y)
    {
        var scanner = new CropMetadataScanner(Width, Height);

        scanner.Append(RealFrame);
        scanner.Append($"frame:3    pts:2   pts_time:2\nlavfi.cropdetect.w={w}\nlavfi.cropdetect.h={h}\n");
        scanner.Append($"lavfi.cropdetect.x={x}\nlavfi.cropdetect.y={y}\n");
        scanner.Complete();

        // The bad frame is ignored; the good one before it still stands.
        Assert.Equal(new PixelRect(0, 276, 3840, 1606), scanner.Last);
    }

    [Fact]
    public void A_frame_missing_a_value_or_values_outside_any_frame_are_not_read()
    {
        var scanner = new CropMetadataScanner(Width, Height);

        scanner.Append("lavfi.cropdetect.w=3840\nlavfi.cropdetect.h=1606\nlavfi.cropdetect.x=0\nlavfi.cropdetect.y=276\n");
        scanner.Append("frame:0    pts:0   pts_time:0\nlavfi.cropdetect.w=3840\nlavfi.cropdetect.h=1606\nlavfi.cropdetect.x=0\n");
        scanner.Complete();

        Assert.Null(scanner.Last);
    }

    [Fact]
    public void An_endless_line_is_dropped_rather_than_read()
    {
        // A line FFmpeg never ends is neither kept whole nor read from its cut end.
        var scanner = new CropMetadataScanner(Width, Height);

        scanner.Append("frame:0    pts:0   pts_time:0\nlavfi.cropdetect.w=3840\nlavfi.cropdetect.h=1606\nlavfi.cropdetect.x=0\n");
        scanner.Append("lavfi.cropdetect.y=" + new string('0', CropMetadataScanner.MaxLineLength * 4) + "276\n");
        scanner.Complete();

        Assert.Null(scanner.Last);
    }

    [Fact]
    public void A_sample_is_asked_for_as_argv_with_the_path_as_one_argument_and_answered_on_stdout()
    {
        const string path = "/data/library/Film; rm -rf $HOME/film.mkv";

        var args = CropDetect.Arguments(path, 1234.5).ToList();

        var input = args.IndexOf("-i");
        Assert.Equal(path, args[input + 1]);
        Assert.Equal("1234.5", args[args.IndexOf("-ss") + 1]);
        Assert.True(args.IndexOf("-ss") < input, "a seek before the input jumps to a keyframe instead of decoding up to it");
        Assert.Contains("nokey", args);
        // FFmpeg's own log quotes the path; only errors are let through, and the answer comes on stdout.
        Assert.Equal("error", args[args.IndexOf("-loglevel") + 1]);
        var filter = args[args.IndexOf("-vf") + 1];
        Assert.Contains("cropdetect=", filter, StringComparison.Ordinal);
        // skip defaults to 2 and would ignore most of a three-frame sample.
        Assert.Contains("skip=0", filter, StringComparison.Ordinal);
        Assert.Contains("metadata=mode=print:file=-", filter, StringComparison.Ordinal);
        Assert.DoesNotContain(args, arg => arg.Contains(path, StringComparison.Ordinal) && arg != path);
    }
}
