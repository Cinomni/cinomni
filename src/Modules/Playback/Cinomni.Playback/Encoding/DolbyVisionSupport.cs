using System.Globalization;
using System.Text.RegularExpressions;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// The pure half of the Dolby Vision probe: reading FFmpeg's Vulkan device listing and libplacebo's version
/// off FFmpeg's verbose log, judging whether that libplacebo's Dolby Vision output can be trusted, and
/// ordering the devices worth a test.
/// </summary>
public static partial class DolbyVisionSupport
{
    /// <summary>
    /// The oldest libplacebo API whose Dolby Vision output was seen to be right. On 6.338 (Ubuntu 24.04)
    /// and on 7.349 (Debian 13) the same frame of a profile 5 sample came out with blocks and stripes that
    /// changed from one run to the next, on llvmpipe with the Mesa of either release and with Mesa 26.3
    /// alike. On 7.360 (Ubuntu 26.04's, with FFmpeg 8.0.1 — the packaged image) and on 7.387 (FFmpeg 9.1)
    /// both profile 5 samples, Dolby's colour pattern and the 4K <i>Sol Levante</i>, came out clean, with
    /// the same bytes on each of three runs. An older libplacebo is not used for Dolby Vision at all: its
    /// picture cannot be promised. This is a floor and not the gate — the gate is the probe's own
    /// conversion on the device.
    /// </summary>
    public const int MinimumLibplaceboApi = 360;

    /// <summary>The setting that names a Vulkan device, quoted back when it matches none.</summary>
    public const string DeviceSetting = "Playback:HardwareAcceleration:VulkanDevice";

    /// <summary>
    /// One row of FFmpeg's "GPU listing": <c>    0: AMD Radeon RX 7800 XT (discrete) (0x747e)</c>, after
    /// the log's own <c>[Vulkan @ 0x…]</c> prefix. A device name can hold parentheses of its own
    /// (<c>llvmpipe (LLVM 20.1.2, 256 bits)</c>), so the kind is read from the end of the line.
    /// </summary>
    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)?(\d{1,3}): (.+) \((integrated|discrete|virtual|software|unknown)\) \(0x[0-9a-fA-F]+\)\s*$")]
    private static partial Regex DeviceLine();

    /// <summary>
    /// libplacebo announcing itself: <c>Initialized libplacebo v6.338.2 (API v338)</c>, or with a git
    /// description between the two for a build from source, <c>v7.371.0 (v7.360.0-126-gf001f1b) (API v371)</c>.
    /// </summary>
    [GeneratedRegex(@"Initialized libplacebo v(\d+\.\d+(?:\.\d+)?)[^\r\n]*?\(API v(\d+)\)")]
    private static partial Regex LibplaceboLine();

    /// <summary>
    /// The devices FFmpeg listed when it opened Vulkan, in its own order — the order an index in
    /// <c>-init_hw_device vulkan=…:N</c> refers to. Empty when the log has no listing: no Vulkan loader,
    /// no driver, or an FFmpeg built without Vulkan.
    /// </summary>
    public static IReadOnlyList<VulkanDevice> ParseDevices(string log)
    {
        var devices = new List<VulkanDevice>();
        var listing = false;
        foreach (var rawLine in log.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (!listing)
            {
                listing = line.Contains("GPU listing:", StringComparison.Ordinal);
                continue;
            }

            var match = DeviceLine().Match(line);
            if (!match.Success)
            {
                break;
            }

            devices.Add(new VulkanDevice(
                int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                match.Groups[2].Value.Trim(),
                match.Groups[3].Value));
        }

        return devices;
    }

    /// <summary>libplacebo's version and API number as it announced itself, or null when it never started.</summary>
    public static (string Version, int Api)? ParseLibplacebo(string log)
    {
        var match = LibplaceboLine().Match(log);
        return match.Success
            ? (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>
    /// The devices worth a test, best first. With no setting, every GPU in listing order and then the CPU
    /// implementations: a GPU converts at many times the speed of llvmpipe. A number keeps only the
    /// device at that index; any other text keeps the devices whose name contains it. A setting that
    /// matches nothing gives nothing — the operator asked for a device this host does not have, and
    /// quietly using another would hide that.
    /// </summary>
    public static IReadOnlyList<VulkanDevice> Candidates(IReadOnlyList<VulkanDevice> devices, string? setting)
    {
        var wanted = setting?.Trim();
        if (string.IsNullOrEmpty(wanted))
        {
            return [.. devices.Where(d => !d.IsSoftware), .. devices.Where(d => d.IsSoftware)];
        }

        if (wanted.All(char.IsAsciiDigit))
        {
            return int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? [.. devices.Where(d => d.Index == index)]
                : [];
        }

        return [.. devices.Where(d => d.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))];
    }
}
