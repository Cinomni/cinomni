using System.Diagnostics;
using System.Globalization;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// The sound the real FFmpeg makes of every speaker layout a film can have. A browser plays AAC only when the
/// stream names its layout by number: with 0 there the layout is described in the stream, and it refuses it.
/// </summary>
public sealed class AacLayoutFfmpegTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-aac-layouts", Guid.NewGuid().ToString("N"));

    public AacLayoutFfmpegTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [FfmpegFact]
    public async Task Every_layout_is_one_a_browser_can_play()
    {
        string[] layouts =
        [
            "mono", "stereo", "2.1", "3.0", "4.0", "quad", "quad(side)", "5.0", "5.0(side)", "5.1", "5.1(side)", "6.1", "7.1", "7.1(wide)",
        ];
        foreach (var layout in layouts)
        {
            foreach (var channels in new int?[] { null, 2, 6 })
            {
                var number = await LayoutNumberAsync(layout, channels);
                Assert.True(number > 0, $"{layout} folded to {channels?.ToString(CultureInfo.InvariantCulture) ?? "nothing"} has no layout number.");
            }
        }
    }

    [FfmpegFact]
    public async Task Surround_with_side_speakers_keeps_its_six_channels() =>
        Assert.Equal(6, await LayoutNumberAsync("5.1(side)", channels: null));

    /// <summary>Encodes with the sound arguments of a real stream and reads the layout number of the first frame.</summary>
    private async Task<int> LayoutNumberAsync(string layout, int? channels)
    {
        var request = new TranscodeRequest(
            Path.Combine(_root, "in.mkv"), _root, "copy", "aac", EncoderBackend.Software, AccelerateDecode: false, AudioStreamIndex: 1, SubtitleStreamIndex: null)
        {
            AudioChannels = channels,
        };
        var stream = FfmpegCommand.Transcode(request, EncoderBackend.Software, segmentSeconds: 6, "/dev/dri/renderD128").ToList();
        var output = Path.Combine(_root, "out.aac");
        List<string> args =
        [
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000,aformat=channel_layouts={layout}", "-t", "0.2",
        ];
        foreach (var flag in new[] { "-c:a", "-b:a", "-ac", "-af" })
        {
            if (stream.IndexOf(flag) is var at and >= 0)
            {
                args.AddRange([flag, stream[at + 1]]);
            }
        }

        args.Add(output);
        using var process = Process.Start(new ProcessStartInfo("ffmpeg", args) { RedirectStandardError = true, UseShellExecute = false })!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{layout}: {errors}");

        var header = await File.ReadAllBytesAsync(output);
        return ((header[2] & 1) << 2) | (header[3] >> 6);
    }
}
