using System.Globalization;
using System.Text;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// The picture inside black bars a file carries, and the size of the frame it was found in: what a
/// conversion crops to, and what it scales from, so the crop never yields more pixels than the frame would.
/// </summary>
public sealed record FrameCrop(PixelRect Picture, int FrameWidth, int FrameHeight);

/// <summary>A rectangle in a video frame's own pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;
}

/// <summary>
/// One sample of FFmpeg's <c>cropdetect</c> filter, as Playback runs it to find black bars a file carries
/// inside its picture. A sample jumps to the keyframe before a point in the film and reads a few
/// keyframes from there: no decoding up to the exact time, and nothing but keyframes decoded.
/// <para>
/// The answer is read from the <c>metadata</c> filter on stdout, and FFmpeg is told to log only errors:
/// its ordinary log quotes the file's path, and a path is hostile input that could print a line of its
/// own. Nothing FFmpeg writes to stderr is read.
/// </para>
/// </summary>
internal static class CropDetect
{
    /// <summary>Keyframes read per sample. <c>reset=0</c> makes the last one the union of all of them.</summary>
    internal const int FramesPerSample = 3;

    /// <summary>
    /// The argv of one sample. <c>limit=24</c> is on the 8-bit scale the frame is converted to first, so
    /// a 10-bit or HDR file's black reads the same as an 8-bit one's; <c>skip=0</c> counts every frame
    /// (the default skips the first two, most of a sample); <c>round=2</c> keeps the exact rows.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string path, double seconds) =>
    [
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error",
        "-noaccurate_seek", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture),
        "-skip_frame", "nokey",
        "-i", path,
        "-map", "0:v:0", "-frames:v", FramesPerSample.ToString(CultureInfo.InvariantCulture),
        "-vf", "format=yuv420p,cropdetect=limit=24:round=2:reset=0:skip=0,metadata=mode=print:file=-",
        "-an", "-sn", "-dn", "-threads", "2",
        "-f", "null", "-",
    ];
}

/// <summary>
/// Reads the <c>metadata</c> filter's report of <c>cropdetect</c> and keeps the rectangle of the last
/// whole frame. Strict, because the text comes from a process fed a hostile file: a frame counts only
/// when it carried all four values, each a plain whole number of at most five digits, describing a
/// rectangle inside the frame. A line longer than <see cref="MaxLineLength"/> is dropped, not cut, so a
/// stream that never ends a line can neither grow the buffer nor be read from its tail.
/// </summary>
internal sealed class CropMetadataScanner(int frameWidth, int frameHeight)
{
    internal const int MaxLineLength = 200;

    private const string FramePrefix = "frame:";
    private const string KeyPrefix = "lavfi.cropdetect.";

    private readonly StringBuilder _line = new();
    private bool _overlong;
    private bool _inFrame;
    private int? _width;
    private int? _height;
    private int? _x;
    private int? _y;

    /// <summary>The rectangle of the last whole, valid frame read so far, or null when there was none.</summary>
    public PixelRect? Last { get; private set; }

    public void Append(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
        {
            if (character is '\n' or '\r')
            {
                EndLine();
            }
            else if (_line.Length < MaxLineLength)
            {
                _line.Append(character);
            }
            else
            {
                _overlong = true;
            }
        }
    }

    /// <summary>Ends the output: a last line without a line break, and the frame it belongs to.</summary>
    public void Complete()
    {
        EndLine();
        EndFrame();
    }

    private void EndLine()
    {
        var line = _overlong ? string.Empty : _line.ToString();
        _line.Clear();
        _overlong = false;

        if (line.StartsWith(FramePrefix, StringComparison.Ordinal))
        {
            EndFrame();
            _inFrame = true;
        }
        else if (_inFrame && line.StartsWith(KeyPrefix, StringComparison.Ordinal))
        {
            Read(line.AsSpan(KeyPrefix.Length));
        }
    }

    private void Read(ReadOnlySpan<char> entry)
    {
        var equals = entry.IndexOf('=');
        if (equals <= 0)
        {
            return;
        }

        var value = WholeNumber(entry[(equals + 1)..]);
        switch (entry[..equals])
        {
            case "w": _width = value; break;
            case "h": _height = value; break;
            case "x": _x = value; break;
            case "y": _y = value; break;
        }
    }

    private void EndFrame()
    {
        if (_inFrame
            && _width is int width && width > 0
            && _height is int height && height > 0
            && _x is int x
            && _y is int y
            && x + width <= frameWidth
            && y + height <= frameHeight)
        {
            Last = new PixelRect(x, y, width, height);
        }

        _inFrame = false;
        _width = _height = _x = _y = null;
    }

    /// <summary>ASCII digits only, one to five of them: a negative, a fraction or anything else is no value.</summary>
    private static int? WholeNumber(ReadOnlySpan<char> text)
    {
        if (text.Length is 0 or > 5)
        {
            return null;
        }

        var value = 0;
        foreach (var character in text)
        {
            if (!char.IsAsciiDigit(character))
            {
                return null;
            }

            value = (value * 10) + (character - '0');
        }

        return value;
    }
}
