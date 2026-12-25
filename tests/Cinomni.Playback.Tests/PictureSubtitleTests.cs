using System.Diagnostics;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Where a picture subtitle ends up, against the real FFmpeg. A subtitle is drawn for a canvas of its own,
/// a disc's 1920×1080, and the film beside it is often another size: a 720p encode, a UHD picture, one cut
/// to its scope. Its place is a place on that canvas, so laid on the film as it is it misses the picture or
/// lands in a corner of it.
/// </summary>
public sealed class PictureSubtitleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-picture-subtitle", Guid.NewGuid().ToString("N"));

    public PictureSubtitleTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [FfmpegTheory]
    [InlineData(640, 360, 640, 360)] // drawn for this very picture
    [InlineData(640, 360, 1920, 1080)] // a disc's subtitle on a smaller encode
    [InlineData(1280, 720, 640, 360)] // and on a larger picture
    [InlineData(640, 268, 1920, 1080)] // a film cut to its scope, with the subtitle of the whole frame
    public async Task A_picture_subtitle_is_drawn_inside_the_picture_whatever_canvas_it_was_made_for(
        int width, int height, int canvasWidth, int canvasHeight)
    {
        // A block along the bottom of the canvas, where a line of dialogue sits.
        var block = new PixelRect(canvasWidth * 3 / 8, canvasHeight * 8 / 10, canvasWidth / 4, canvasHeight / 10);
        var subtitle = Path.Combine(_root, "block.sup");
        await File.WriteAllBytesAsync(subtitle, PresentationGraphics(canvasWidth, canvasHeight, block));
        var source = Path.Combine(_root, "source.mkv");
        await RunAsync("-y", "-f", "lavfi", "-i", $"color=c=0x406080:size={width}x{height}:rate=24:duration=4", "-i", subtitle,
            "-map", "0", "-map", "1", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:s", "copy", source);
        var output = Path.Combine(_root, "out");
        Directory.CreateDirectory(output);
        var request = new TranscodeRequest(source, output, "libx264", "aac", EncoderBackend.Software, false, null, 1)
        {
            BurnInSubtitleIndex = 1,
            SourceSize = (width, height),
        };

        await RunAsync([.. FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/null")]);

        var frame = await FrameAsync(Path.Combine(output, FfmpegCommand.ManifestName), width, height);
        // The canvas is fitted into the picture whole and centred, so the block keeps its shape and its place.
        var scale = Math.Min((double)width / canvasWidth, (double)height / canvasHeight);
        var centreY = (int)((height - (canvasHeight * scale)) / 2 + (canvasHeight * 0.85 * scale));
        var halfWidth = (int)(canvasWidth / 8 * scale);
        Assert.True(IsMagenta(frame, width, width / 2, centreY), "the block is not where it belongs");
        Assert.True(IsMagenta(frame, width, (width / 2) - halfWidth + 6, centreY), "the block is too narrow");
        Assert.False(IsMagenta(frame, width, (width / 2) - halfWidth - 6, centreY), "the block is too wide");
        var expected = canvasWidth / 4 * scale * (canvasHeight / 10) * scale;
        Assert.InRange(Enumerable.Range(0, width * height).Count(i => IsMagenta(frame, width, i % width, i / width)), expected * 0.85, expected * 1.1);
    }

    private static bool IsMagenta(byte[] frame, int width, int x, int y)
    {
        var at = ((y * width) + x) * 3;
        return frame[at] > 170 && frame[at + 1] < 90 && frame[at + 2] > 170;
    }

    /// <summary>
    /// A subtitle of the kind a Blu-ray carries, written by hand because FFmpeg only reads them: one magenta
    /// block from the start. Five segments, each with "PG", two 90 kHz times, a type and a length.
    /// </summary>
    private static byte[] PresentationGraphics(int width, int height, PixelRect block)
    {
        byte[] line = [0, (byte)(0xC0 | (block.Width >> 8)), (byte)block.Width, 1, 0, 0]; // one run, end of line
        byte[] picture = [.. Enumerable.Repeat(line, block.Height).SelectMany(l => l)];
        var length = picture.Length + 4;
        return
        [
            .. Segment(0x16, [.. Two(width), .. Two(height), 0x10, 0, 0, 0x80, 0, 0, 1, 0, 0, 0, 0, .. Two(block.X), .. Two(block.Y)]),
            .. Segment(0x17, [1, 0, .. Two(block.X), .. Two(block.Y), .. Two(block.Width), .. Two(block.Height)]),
            .. Segment(0x14, [0, 0, 1, 78, 230, 214, 255]), // magenta, as Y, Cr, Cb and alpha
            .. Segment(0x15, [0, 0, 0, 0xC0, (byte)(length >> 16), .. Two(length & 0xFFFF), .. Two(block.Width), .. Two(block.Height), .. picture]),
            .. Segment(0x80, []),
        ];

        static byte[] Two(int value) => [(byte)(value >> 8), (byte)value];
        static byte[] Segment(byte type, byte[] body) => [(byte)'P', (byte)'G', 0, 0, 0, 0, 0, 0, 0, 0, type, .. Two(body.Length), .. body];
    }

    /// <summary>The picture two seconds into the stream, as rows of red, green and blue.</summary>
    private static async Task<byte[]> FrameAsync(string manifest, int width, int height)
    {
        var frame = await RunAsync("-ss", "2", "-i", manifest, "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-");
        Assert.Equal(width * height * 3, frame.Length);
        return frame;
    }

    private static async Task<byte[]> RunAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments.Prepend("-nostdin"))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        using var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        var log = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await copy;
        Assert.True(process.ExitCode == 0, await log);
        return output.ToArray();
    }
}
