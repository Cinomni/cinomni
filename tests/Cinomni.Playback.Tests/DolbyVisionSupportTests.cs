using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Pure unit tests for the Dolby Vision half of the hardware probe: FFmpeg's Vulkan listing and
/// libplacebo's version as two real builds print them, the version gate, and the order devices are tried in.
/// </summary>
public sealed class DolbyVisionSupportTests
{
    /// <summary>What FFmpeg 8.0.1 (Ubuntu 26.04, the packaged image) printed with llvmpipe as its only device.</summary>
    private const string ResoluteLog = """
        [Vulkan @ 0x5b2f779fecc0] GPU listing:
        [Vulkan @ 0x5b2f779fecc0]     0: llvmpipe (LLVM 22.1.2, 256 bits) (software) (0x0)
        [Vulkan @ 0x5b2f779fecc0] Device 0 selected: llvmpipe (LLVM 22.1.2, 256 bits) (software) (0x0)
        [libplacebo @ 0x5b2f79684e40] Initialized libplacebo v7.360.0 (API v360)
        """;

    /// <summary>What FFmpeg 6.1.1 (Ubuntu 24.04, the image before) printed with llvmpipe as its only device.</summary>
    private const string UbuntuImageLog = """
        [AVHWDeviceContext @ 0x5b5d18d66e40] Using instance extension VK_KHR_portability_enumeration
        [AVHWDeviceContext @ 0x5b5d18d66e40] GPU listing:
        [AVHWDeviceContext @ 0x5b5d18d66e40]     0: llvmpipe (LLVM 20.1.2, 256 bits) (software) (0x0)
        [AVHWDeviceContext @ 0x5b5d18d66e40] Device 0 selected: llvmpipe (LLVM 20.1.2, 256 bits) (software) (0x0)
        [AVHWDeviceContext @ 0x5b5d18d66e40] Queue families:
        [AVHWDeviceContext @ 0x5b5d18d66e40]     0: graphics compute transfer sparse (queues: 1)
        [libplacebo @ 0x5b5d18e01500] Initialized libplacebo v6.338.2 (API v338)
        """;

    /// <summary>
    /// What FFmpeg 9.0.2 on Windows printed with two AMD GPUs, the discrete one listed first. Its
    /// libplacebo is a build from source, which puts its git description inside the line.
    /// </summary>
    private const string WindowsLog = "[Vulkan @ 000002452c503240] GPU listing:\r\n"
        + "[Vulkan @ 000002452c503240]     0: AMD Radeon RX 7800 XT (discrete) (0x747e)\r\n"
        + "[Vulkan @ 000002452c503240]     1: AMD Radeon(TM) Graphics (integrated) (0x13c0)\r\n"
        + "[Vulkan @ 000002452c503240] Device 0 selected: AMD Radeon RX 7800 XT (discrete) (0x747e)\r\n"
        + "[libplacebo @ 000001dbc78d5cc0] Initialized libplacebo v7.371.0 (v7.360.0-126-gf001f1b) (API v371)\r\n";

    /// <summary>What Debian sid's FFmpeg 9.1 printed: the libplacebo whose Dolby Vision picture was seen right.</summary>
    private const string SidLog = "[libplacebo @ 0x5fd69dd70300] Initialized libplacebo v7.387.0 (API v387)\n";

    private static readonly VulkanDevice Llvmpipe = new(0, "llvmpipe (LLVM 20.1.2, 256 bits)", "software");
    private static readonly VulkanDevice Arc = new(1, "Intel(R) Arc(tm) A380 Graphics (DG2)", "discrete");
    private static readonly VulkanDevice Integrated = new(2, "AMD Radeon(TM) Graphics", "integrated");

    [Fact]
    public void The_listing_keeps_a_device_name_that_has_parentheses_of_its_own()
    {
        var devices = DolbyVisionSupport.ParseDevices(UbuntuImageLog);

        var device = Assert.Single(devices);
        Assert.Equal(0, device.Index);
        Assert.Equal("llvmpipe (LLVM 20.1.2, 256 bits)", device.Name);
        Assert.True(device.IsSoftware);
    }

    [Fact]
    public void The_packaged_ffmpeg_8_listing_and_libplacebo_line_read_the_same_way()
    {
        Assert.Equal([new VulkanDevice(0, "llvmpipe (LLVM 22.1.2, 256 bits)", "software")], DolbyVisionSupport.ParseDevices(ResoluteLog));
        Assert.Equal(("7.360.0", 360), DolbyVisionSupport.ParseLibplacebo(ResoluteLog));
    }

    [Fact]
    public void The_listing_stops_where_the_devices_end_and_the_queue_families_begin()
    {
        // The queue family rows are numbered the same way; only the device rows carry a kind and an id.
        Assert.Single(DolbyVisionSupport.ParseDevices(UbuntuImageLog));
    }

    [Fact]
    public void The_listing_reads_every_gpu_with_its_kind_from_a_windows_build()
    {
        var devices = DolbyVisionSupport.ParseDevices(WindowsLog);

        Assert.Equal(
            [new VulkanDevice(0, "AMD Radeon RX 7800 XT", "discrete"), new VulkanDevice(1, "AMD Radeon(TM) Graphics", "integrated")],
            devices);
        Assert.All(devices, d => Assert.False(d.IsSoftware));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Device creation failed: -19.\nError parsing global options: No such device")]
    [InlineData("[AVHWDeviceContext @ 0x1] GPU listing:\n[AVHWDeviceContext @ 0x1] Device 0 selected: x")]
    public void A_log_without_a_listing_names_no_device(string log)
    {
        Assert.Empty(DolbyVisionSupport.ParseDevices(log));
    }

    [Fact]
    public void Libplacebo_s_version_and_api_are_read_as_it_announced_them()
    {
        Assert.Equal(("6.338.2", 338), DolbyVisionSupport.ParseLibplacebo(UbuntuImageLog));
        Assert.Equal(("7.371.0", 371), DolbyVisionSupport.ParseLibplacebo(WindowsLog));
        Assert.Equal(("7.387.0", 387), DolbyVisionSupport.ParseLibplacebo(SidLog));
        Assert.Null(DolbyVisionSupport.ParseLibplacebo("Failed creating Vulkan device!"));
    }

    [Fact]
    public void Only_a_libplacebo_whose_dolby_vision_picture_was_seen_right_passes_the_floor()
    {
        // 6.338 (Ubuntu 24.04) was seen wrong; 7.360 (Ubuntu 26.04, this image) and 7.387 were seen right.
        Assert.True(DolbyVisionSupport.ParseLibplacebo(UbuntuImageLog)!.Value.Api < DolbyVisionSupport.MinimumLibplaceboApi);
        Assert.False(DolbyVisionSupport.ParseLibplacebo(ResoluteLog)!.Value.Api < DolbyVisionSupport.MinimumLibplaceboApi);
        Assert.False(DolbyVisionSupport.ParseLibplacebo(WindowsLog)!.Value.Api < DolbyVisionSupport.MinimumLibplaceboApi);
        Assert.False(DolbyVisionSupport.ParseLibplacebo(SidLog)!.Value.Api < DolbyVisionSupport.MinimumLibplaceboApi);
    }

    [Fact]
    public void With_no_setting_every_gpu_is_tried_before_the_cpu_in_listing_order()
    {
        var candidates = DolbyVisionSupport.Candidates([Llvmpipe, Arc, Integrated], setting: "");

        Assert.Equal([Arc, Integrated, Llvmpipe], candidates);
    }

    [Fact]
    public void A_number_names_the_device_at_that_index_and_nothing_else()
    {
        Assert.Equal([Integrated], DolbyVisionSupport.Candidates([Llvmpipe, Arc, Integrated], "2"));
        Assert.Equal([Llvmpipe], DolbyVisionSupport.Candidates([Llvmpipe, Arc, Integrated], " 0 "));
    }

    [Fact]
    public void Text_names_the_devices_whose_name_contains_it_whatever_the_case()
    {
        Assert.Equal([Arc], DolbyVisionSupport.Candidates([Llvmpipe, Arc, Integrated], "arc"));
        Assert.Equal([Llvmpipe], DolbyVisionSupport.Candidates([Llvmpipe, Arc, Integrated], "LLVMPIPE"));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("99999999999999999999")]
    [InlineData("nvidia")]
    public void A_setting_that_matches_no_device_gives_none_rather_than_another(string setting)
    {
        Assert.Empty(DolbyVisionSupport.Candidates([Llvmpipe, Arc], setting));
    }
}
