using System.Diagnostics;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// The Dolby Vision argv run by a real FFmpeg, where the machine has one with libplacebo and a Vulkan
/// device: the listing reads, the colour test converts, and a transcode shaped like a Dolby Vision one
/// writes its playlist. A generated picture carries no Dolby Vision metadata, so these prove the argv and
/// the device, not the colour; the colour was compared by eye on a real profile 5 sample (DEPLOYMENT.md).
/// Skipped anywhere else, CI included.
/// </summary>
public sealed class DolbyVisionFfmpegTests
{
    [VulkanFfmpegFact]
    public async Task The_listing_names_the_devices_and_the_libplacebo_that_started_on_them()
    {
        var run = await FfmpegRun.RunAsync(FfmpegCommand.VulkanListing());

        Assert.NotEmpty(DolbyVisionSupport.ParseDevices(run.Stderr));
        Assert.NotNull(DolbyVisionSupport.ParseLibplacebo(run.Stderr));
    }

    [VulkanFfmpegFact]
    public async Task The_colour_test_converts_on_the_device_a_probe_would_try_first()
    {
        var device = await FirstCandidateAsync();

        var run = await FfmpegRun.RunAsync(FfmpegCommand.ColourTest(device.Index));

        Assert.True(run.ExitCode == 0, run.Stderr);
    }

    [VulkanFfmpegFact]
    public async Task A_transcode_shaped_like_a_dolby_vision_one_writes_its_playlist()
    {
        var device = await FirstCandidateAsync();
        var work = Directory.CreateTempSubdirectory("cinomni-dolby-vision-");
        try
        {
            // A lossless 10-bit BT.2020 PQ clip: what the chain sees of a Dolby Vision file, less the RPU.
            var clip = Path.Combine(work.FullName, "hdr.mkv");
            var made = await FfmpegRun.RunAsync([
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=25:d=2,format=yuv420p10le",
                "-c:v", "ffv1", "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc", clip,
            ]);
            Assert.True(made.ExitCode == 0, made.Stderr);

            var output = work.CreateSubdirectory("out").FullName;
            var request = new TranscodeRequest(
                clip, output, "libx264", "aac", EncoderBackend.Software, AccelerateDecode: false,
                AudioStreamIndex: null, SubtitleStreamIndex: null, MaxHeight: 240)
            {
                ToneMap = true,
                DolbyVisionDevice = device.Index,
            };
            var run = await FfmpegRun.RunAsync(
                FfmpegCommand.Transcode(request, EncoderBackend.Software, segmentSeconds: 1, "/dev/dri/renderD128"));

            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.True(File.Exists(Path.Combine(output, FfmpegCommand.ManifestName)));
            Assert.NotEmpty(Directory.EnumerateFiles(output, "seg_*.ts"));
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover temp directory must never fail a test run.
            }
        }
    }

    [VulkanFfmpegFact]
    public async Task The_real_probe_reads_this_ffmpeg_s_listings_and_proves_dolby_vision_colour()
    {
        // The whole probe against the real binary: its -hwaccels, -encoders and -filters parsing, the
        // Vulkan listing, libplacebo's version, and the conversion test, as a startup would run them.
        var probe = new FfmpegHardwareCapabilityProbe(
            new HardwareCapabilityProbeOptions
            {
                BinaryPath = "ffmpeg",
                DevicePath = "/nonexistent/renderD128",
                NvidiaDevicePath = "/nonexistent/nvidiactl",
                Timeout = TimeSpan.FromSeconds(30),
            },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FfmpegHardwareCapabilityProbe>.Instance);

        var capabilities = await probe.ProbeAsync();

        Assert.NotNull(capabilities.Report);
        Assert.NotEmpty(capabilities.Report.Hwaccels);
        Assert.True(capabilities.ToneMapping);
        Assert.True(capabilities.SubtitleOverlay);
        var dolbyVision = capabilities.Report.DolbyVision;
        Assert.True(capabilities.DolbyVision is not null, dolbyVision.Unavailable);
        Assert.NotNull(dolbyVision.Libplacebo);
        Assert.NotEmpty(dolbyVision.Devices);
        Assert.Contains(dolbyVision.Tests, t => t.Passed);
    }

    private static async Task<VulkanDevice> FirstCandidateAsync()
    {
        var run = await FfmpegRun.RunAsync(FfmpegCommand.VulkanListing());
        return DolbyVisionSupport.Candidates(DolbyVisionSupport.ParseDevices(run.Stderr), setting: null)[0];
    }
}

/// <summary>
/// A fact that needs an <c>ffmpeg</c> on the PATH with a libplacebo filter and at least one Vulkan device.
/// Asked once. Skipped rather than returning early, which xUnit 2 would report as passed.
/// </summary>
public sealed class VulkanFfmpegFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Missing = new(Probe);

    public VulkanFfmpegFactAttribute()
    {
        if (Missing.Value is { } missing)
        {
            Skip = missing;
        }
    }

    private static string? Probe()
    {
        try
        {
            var filters = FfmpegRun.RunAsync(["-hide_banner", "-filters"]).GetAwaiter().GetResult();
            if (!filters.Stdout.Contains(" libplacebo ", StringComparison.Ordinal))
            {
                return "No ffmpeg with a libplacebo filter on the PATH.";
            }

            var listing = FfmpegRun.RunAsync(FfmpegCommand.VulkanListing()).GetAwaiter().GetResult();
            return DolbyVisionSupport.ParseDevices(listing.Stderr).Count == 0
                ? "The ffmpeg on the PATH lists no Vulkan device."
                : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return $"No ffmpeg could be run ({exception.Message}).";
        }
    }
}

/// <summary>Runs the ffmpeg on the PATH with an argv and a minute's limit, both pipes drained.</summary>
internal static class FfmpegRun
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    public static async Task<Result> RunAsync(IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("ffmpeg did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ffmpeg ran for more than a minute.");
        }

        return new Result(process.ExitCode, await stdout, await stderr);
    }
}
