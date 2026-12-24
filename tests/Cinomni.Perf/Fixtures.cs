using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Cinomni.Perf;

/// <summary>What a generated media file is, read back from the file itself so the catalogue rows describe it truthfully.</summary>
internal sealed record FixtureInfo(
    string Path,
    long Size,
    double DurationSeconds,
    long Bitrate,
    string VideoCodec,
    int Width,
    int Height,
    string AudioCodec,
    int AudioChannels);

/// <summary>
/// The small real files the playback and scan scenarios use, generated with the FFmpeg on the machine. Nothing is
/// downloaded: a test picture and a sine tone, so the numbers do not depend on anybody's media.
/// </summary>
internal static class Fixtures
{
    public const string DirectName = "direct.mp4";

    public const string RemuxName = "remux.mkv";

    public const string ConvertName = "convert.mp4";

    public const string TinyName = "tiny.mp4";

    public static string Folder => Path.Combine(Defaults.DataRoot, "fixtures");

    public static string PathOf(string name) => Path.Combine(Folder, name);

    /// <summary>Creates whatever is missing. A file already there is kept, so a second seed does not spend the minute again.</summary>
    public static async Task EnsureAsync()
    {
        Directory.CreateDirectory(Folder);

        await MakeAsync(DirectName,
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=90",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=90",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "48",
            "-c:a", "aac", "-ac", "2", "-b:a", "96k", "-movflags", "+faststart");

        if (!File.Exists(PathOf(RemuxName)))
        {
            await RunFfmpegAsync("-y", "-i", PathOf(DirectName), "-c", "copy", PathOf(RemuxName));
        }

        await MakeAsync(ConvertName,
            "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=24:duration=40",
            "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=40",
            "-c:v", "libx265", "-preset", "ultrafast", "-crf", "28", "-pix_fmt", "yuv420p", "-tag:v", "hvc1",
            "-x265-params", "log-level=error:keyint=48:min-keyint=48",
            "-c:a", "aac", "-ac", "2", "-b:a", "96k", "-movflags", "+faststart");

        await MakeAsync(TinyName,
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=2",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ac", "2", "-b:a", "64k", "-movflags", "+faststart");
    }

    private static async Task MakeAsync(string name, params string[] arguments)
    {
        if (File.Exists(PathOf(name)))
        {
            return;
        }

        await RunFfmpegAsync(["-y", .. arguments, PathOf(name)]);
    }

    private static async Task RunFfmpegAsync(params string[] arguments)
    {
        var (code, _, error) = await Shell.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", .. arguments]);
        if (code != 0)
        {
            throw new InvalidOperationException($"ffmpeg failed ({code}): {error}");
        }
    }

    public static async Task<FixtureInfo> DescribeAsync(string path)
    {
        var (code, output, error) = await Shell.RunAsync(
            "ffprobe", ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path]);
        if (code != 0)
        {
            throw new InvalidOperationException($"ffprobe failed on {path}: {error}");
        }

        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        var video = root.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
        var audio = root.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "audio");
        var format = root.GetProperty("format");
        return new FixtureInfo(
            path,
            new FileInfo(path).Length,
            double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture),
            long.Parse(format.GetProperty("bit_rate").GetString()!, CultureInfo.InvariantCulture),
            video.GetProperty("codec_name").GetString()!,
            video.GetProperty("width").GetInt32(),
            video.GetProperty("height").GetInt32(),
            audio.GetProperty("codec_name").GetString()!,
            audio.GetProperty("channels").GetInt32());
    }

    /// <summary>
    /// A copy of the tiny file that differs from every other and is large enough to count as a movie: it ends in a "free" box,
    /// a legal MP4 atom a reader skips, whose size is unique and whose body is a hole in the file, so a thousand of them
    /// are a thousand different sizes and fingerprints and cost no disk.
    /// </summary>
    public static void WriteVariant(string source, string destination, int number)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        var baseLength = new FileInfo(destination).Length;
        var payload = new byte[24];
        new Random(number).NextBytes(payload);
        var total = 8L + payload.Length + 52L * 1024 * 1024 + number;
        using var stream = new FileStream(destination, FileMode.Open, FileAccess.Write);
        stream.Seek(0, SeekOrigin.End);
        Span<byte> header = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, (int)total);
        "free"u8.CopyTo(header[4..]);
        stream.Write(header);
        stream.Write(payload);
        stream.SetLength(baseLength + total);
    }

    /// <summary>A hard link: another name for the same bytes, so six thousand library files cost one file of disk.</summary>
    public static void HardLink(string source, string destination)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
        {
            return;
        }

        if (Native.link(source, destination) != 0)
        {
            throw new IOException($"link({source}, {destination}) failed with errno {Marshal.GetLastWin32Error()}.");
        }
    }

    private static class Native
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int link(string oldPath, string newPath);
    }
}
