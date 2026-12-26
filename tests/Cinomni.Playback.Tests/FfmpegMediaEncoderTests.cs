using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Pure unit tests for the argv <see cref="FfmpegCommand"/> builds — process invocation itself is a
/// deployment concern, on the same precedent as <c>FfmpegHardwareCapabilityProbeTests</c>.
/// </summary>
public sealed class FfmpegMediaEncoderTests
{
    private const string DevicePath = "/dev/dri/renderD128";
    private const string Fit720 = "w='min(iw,1280)':h='min(ih,720)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    private static TranscodeRequest Request(
        EncoderBackend backend = EncoderBackend.Software,
        bool accelerateDecode = false,
        string videoCodec = "libx264",
        int? maxWidth = null,
        int? maxHeight = null,
        int? maxBitrateKbps = null) =>
        new("/lib/film.mkv", "/tx/session", videoCodec, videoCodec == "copy" ? "copy" : "aac", backend, accelerateDecode,
            AudioStreamIndex: 1, SubtitleStreamIndex: null, maxWidth, maxHeight, maxBitrateKbps);

    private static IReadOnlyList<string> Args(TranscodeRequest request, EncoderBackend? backend = null) =>
        FfmpegCommand.Transcode(request, backend ?? request.Backend, segmentSeconds: 6, DevicePath);

    /// <summary>The value following <paramref name="flag"/> in the argv.</summary>
    private static string After(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0, $"'{flag}' is not in: {string.Join(' ', args)}");
        return args[index + 1];
    }

    [Theory]
    [InlineData(EncoderBackend.Software, VideoOutputCodec.H264, "libx264")]
    [InlineData(EncoderBackend.Software, VideoOutputCodec.Hevc, "libx265")]
    [InlineData(EncoderBackend.Vaapi, VideoOutputCodec.Hevc, "hevc_vaapi")]
    [InlineData(EncoderBackend.Qsv, VideoOutputCodec.H264, "h264_qsv")]
    [InlineData(EncoderBackend.Nvenc, VideoOutputCodec.Hevc, "hevc_nvenc")]
    [InlineData(EncoderBackend.Amf, VideoOutputCodec.H264, "h264_amf")]
    [InlineData(EncoderBackend.Amf, VideoOutputCodec.Hevc, "hevc_amf")]
    public void Each_backend_and_codec_has_its_own_encoder(EncoderBackend backend, VideoOutputCodec codec, string expected)
    {
        Assert.Equal(expected, FfmpegCommand.EncoderName(backend, codec));
    }

    [Fact]
    public void A_software_transcode_decodes_scales_and_encodes_in_system_memory()
    {
        var args = Args(Request(maxWidth: 1280, maxHeight: 720));

        Assert.DoesNotContain("-hwaccel", args);
        Assert.Equal($"scale={Fit720},format=yuv420p", After(args, "-vf"));
        Assert.Equal("libx264", After(args, "-c:v"));
        Assert.Equal("veryfast", After(args, "-preset"));
        Assert.Equal("23", After(args, "-crf"));
        Assert.EndsWith("seg_%03d.ts", After(args, "-hls_segment_filename"), StringComparison.Ordinal);
    }

    [Fact]
    public void Vaapi_with_hardware_decode_keeps_the_frame_on_the_device_and_scales_there()
    {
        var args = Args(Request(EncoderBackend.Vaapi, accelerateDecode: true, maxWidth: 1280, maxHeight: 720));

        Assert.Equal($"vaapi=va:{DevicePath}", After(args, "-init_hw_device"));
        Assert.Equal("vaapi", After(args, "-hwaccel_output_format"));
        Assert.Equal($"scale_vaapi={Fit720}:format=nv12", After(args, "-vf"));
        Assert.Equal("h264_vaapi", After(args, "-c:v"));
        Assert.Equal("CQP", After(args, "-rc_mode"));
    }

    [Fact]
    public void Vaapi_without_hardware_decode_uploads_software_frames_to_the_device()
    {
        var args = Args(Request(EncoderBackend.Vaapi));

        Assert.DoesNotContain("-hwaccel", args);
        Assert.Equal("format=nv12,hwupload", After(args, "-vf"));
        Assert.Equal("va", After(args, "-filter_hw_device"));
    }

    [Fact]
    public void Nvenc_with_hardware_decode_uses_cuda_frames_and_the_cuda_scaler()
    {
        var args = Args(Request(EncoderBackend.Nvenc, accelerateDecode: true, maxHeight: 1080));

        Assert.Equal("cuda", After(args, "-hwaccel"));
        Assert.Equal("cuda", After(args, "-hwaccel_output_format"));
        Assert.StartsWith("scale_cuda=", After(args, "-vf"), StringComparison.Ordinal);
        Assert.EndsWith(":format=yuv420p", After(args, "-vf"), StringComparison.Ordinal);
        Assert.Equal("p3", After(args, "-preset"));
        Assert.Equal("23", After(args, "-cq"));
    }

    [Fact]
    public void Tone_mapping_decodes_on_the_device_but_filters_in_system_memory()
    {
        // Decode is the expensive half of a 4K HEVC source, so it stays on the GPU; the frame comes down
        // for zscale/tonemap and goes back up for the encoder.
        var request = Request(EncoderBackend.Vaapi, accelerateDecode: true, maxHeight: 1080) with { ToneMap = true };

        var args = Args(request);

        Assert.Equal("vaapi", After(args, "-hwaccel"));
        Assert.DoesNotContain("-hwaccel_output_format", args);
        // Scaled first: tone mapping on float planes costs a quarter as much at 1080p as at 4K.
        var chain = After(args, "-vf");
        Assert.StartsWith("scale=", chain, StringComparison.Ordinal);
        Assert.Contains("," + FfmpegCommand.ToneMapChain(ToneMapAlgorithm.Hable) + ",", chain, StringComparison.Ordinal);
        Assert.EndsWith("format=nv12,hwupload", chain, StringComparison.Ordinal);
    }

    [Fact]
    public void A_picture_subtitle_is_burned_in_before_the_picture_is_scaled()
    {
        var request = Request(maxWidth: 1280, maxHeight: 720) with { BurnInSubtitleIndex = 21 };

        var args = Args(request);

        Assert.DoesNotContain("-vf", args);
        Assert.Equal($"[0:v:0][0:21]overlay=eof_action=pass,scale={Fit720},format=yuv420p[v]", After(args, "-filter_complex"));
        Assert.Equal("[v]", After(args, "-map"));
    }

    private static readonly FrameCrop Scope = new(new PixelRect(0, 138, 1920, 804), 1920, 1080);

    /// <summary>A 2.39:1 film stored as UHD: 280 rows of bar above and below a 3840×1600 picture.</summary>
    private static readonly FrameCrop UhdScope = new(new PixelRect(0, 280, 3840, 1600), 3840, 2160);

    [Fact]
    public void A_film_with_bars_in_its_frame_is_cropped_to_its_picture_and_scaled_as_its_frame_would_be()
    {
        // The frame would have been brought to 1280×720; the picture inside it comes out at that scale.
        var request = Request(maxWidth: 1280, maxHeight: 720) with { Crop = Scope };

        var args = Args(request);

        Assert.Equal("crop=1920:804:0:138,scale=1280:536,format=yuv420p", After(args, "-vf"));
    }

    [Theory]
    [InlineData(null, 1080, 1920, 800)]
    [InlineData(null, 720, 1280, 532)]
    [InlineData(1280, 720, 1280, 532)]
    [InlineData(1920, null, 1920, 800)]
    public void A_crop_never_makes_more_pixels_than_the_frame_would_have_had(
        int? maxWidth, int? maxHeight, int width, int height)
    {
        // A height cap applied to the cropped picture would fit 1600 rows into 1080 and widen it to 2592.
        Assert.Equal((width, height), FfmpegCommand.CroppedSize(UhdScope, maxWidth, maxHeight));
        Assert.Contains(
            $"crop=3840:1600:0:280,scale={width}:{height},",
            After(Args(Request(maxWidth: maxWidth, maxHeight: maxHeight) with { Crop = UhdScope }), "-vf"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_crop_is_never_scaled_up_nor_scaled_at_all_without_a_cap()
    {
        Assert.Null(FfmpegCommand.CroppedSize(Scope, maxWidth: null, maxHeight: null));
        Assert.Null(FfmpegCommand.CroppedSize(Scope, maxWidth: 3840, maxHeight: 2160));
        Assert.Equal("crop=1920:804:0:138,format=yuv420p", After(Args(Request(maxHeight: 2160) with { Crop = Scope }), "-vf"));
    }

    [Fact]
    public void A_crop_comes_before_tone_mapping_too()
    {
        var request = Request(maxHeight: 720) with { Crop = Scope, ToneMap = true };

        var chain = After(Args(request), "-vf");

        Assert.StartsWith("crop=1920:804:0:138,scale=1280:536,", chain, StringComparison.Ordinal);
        Assert.Contains("," + FfmpegCommand.ToneMapChain(ToneMapAlgorithm.Hable) + ",", chain, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(EncoderBackend.Vaapi, "format=nv12,hwupload")]
    [InlineData(EncoderBackend.Nvenc, "format=yuv420p")]
    public void A_crop_takes_the_frame_off_the_device_but_decodes_it_there(EncoderBackend backend, string tail)
    {
        // The device scalers do not crop, so the frame comes down for the crop like it does for tone mapping.
        var request = Request(backend, accelerateDecode: true, maxHeight: 720) with { Crop = Scope };

        var args = Args(request);

        Assert.Contains("-hwaccel", args);
        Assert.DoesNotContain("-hwaccel_output_format", args);
        var chain = After(args, "-vf");
        Assert.StartsWith("crop=1920:804:0:138,scale=1280:536,", chain, StringComparison.Ordinal);
        Assert.EndsWith(tail, chain, StringComparison.Ordinal);
    }

    [Fact]
    public void A_remux_never_crops()
    {
        var args = Args(Request(videoCodec: "copy") with { Crop = Scope });

        Assert.DoesNotContain("-vf", args);
        Assert.DoesNotContain(args, a => a.Contains("crop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, 138, 1920, 804, 0, 138, 1920, 804)]
    [InlineData(1, 139, 1917, 801, 2, 140, 1916, 800)]
    [InlineData(3, 3, 7, 7, 4, 4, 6, 6)]
    public void A_crop_lands_on_even_pixels_inside_the_picture(
        int x, int y, int width, int height, int evenX, int evenY, int evenWidth, int evenHeight)
    {
        Assert.Equal(new PixelRect(evenX, evenY, evenWidth, evenHeight), FfmpegCommand.EvenCrop(new PixelRect(x, y, width, height)));
    }

    [Fact]
    public void A_sliver_or_a_rectangle_off_the_frame_is_no_crop()
    {
        Assert.Null(FfmpegCommand.EvenCrop(new PixelRect(1, 1, 2, 2)));
        Assert.Null(FfmpegCommand.EvenCrop(new PixelRect(-2, 0, 100, 100)));
        Assert.Null(FfmpegCommand.EvenCrop(new PixelRect(0, 0, 0, 100)));
    }

    [Fact]
    public void Hevc_output_is_tagged_for_browsers_and_segmented_as_fragmented_mp4()
    {
        var request = Request(EncoderBackend.Nvenc, videoCodec: "libx265") with { Fmp4Segments = true };

        var args = Args(request);

        Assert.Equal("hevc_nvenc", After(args, "-c:v"));
        Assert.Equal("hvc1", After(args, "-tag:v"));
        Assert.Equal("fmp4", After(args, "-hls_segment_type"));
        Assert.Equal(FfmpegCommand.InitSegmentName, After(args, "-hls_fmp4_init_filename"));
        Assert.EndsWith("seg_%03d.m4s", After(args, "-hls_segment_filename"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_software_retry_of_a_hardware_plan_carries_no_device_options()
    {
        var args = Args(Request(EncoderBackend.Vaapi, accelerateDecode: true), EncoderBackend.Software);

        Assert.DoesNotContain("-init_hw_device", args);
        Assert.DoesNotContain("-hwaccel", args);
        Assert.Equal("libx264", After(args, "-c:v"));
        Assert.Equal("format=yuv420p", After(args, "-vf"));
    }

    [Fact]
    public void A_remux_copies_the_video_and_never_touches_a_device()
    {
        var args = Args(Request(EncoderBackend.Vaapi, accelerateDecode: true, videoCodec: "copy"));

        Assert.Equal("copy", After(args, "-c:v"));
        Assert.Equal("copy", After(args, "-c:a"));
        Assert.DoesNotContain("-init_hw_device", args);
        Assert.DoesNotContain("-vf", args);
    }

    [Fact]
    public void Audio_is_folded_to_the_planned_channels_at_the_operators_bitrate()
    {
        var request = Request() with { AudioChannels = 2, Tuning = EncodeTuning.Default with { AudioBitrateKbps = 160 } };

        var args = Args(request);

        Assert.Equal("aac", After(args, "-c:a"));
        Assert.Equal("160k", After(args, "-b:a"));
        Assert.Equal("2", After(args, "-ac"));
        Assert.Equal(FfmpegCommand.AacLayoutFilter, After(args, "-af"));
        // A filter and a copy exclude each other: FFmpeg refuses to start.
        Assert.DoesNotContain("-af", Args(request with { AudioCodec = "copy" }));
    }

    [Theory]
    [InlineData(EncoderBackend.Software, new[] { "-maxrate", "4000k", "-bufsize", "8000k" })]
    [InlineData(EncoderBackend.Nvenc, new[] { "-b:v", "4000k", "-maxrate", "4000k", "-bufsize", "8000k" })]
    [InlineData(EncoderBackend.Vaapi, new[] { "-rc_mode", "VBR", "-b:v", "4000k" })]
    [InlineData(EncoderBackend.Amf, new[] { "-rc", "vbr_peak", "-b:v", "4000k" })]
    public void A_bitrate_ceiling_caps_every_encoder(EncoderBackend backend, string[] expected)
    {
        var args = FfmpegCommand.RateControl(backend, VideoOutputCodec.H264, EncodeTuning.Default, maxBitrateKbps: 4000);

        var joined = string.Join(' ', args);
        Assert.Contains(string.Join(' ', expected), joined, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_segment_starts_on_a_keyframe()
    {
        var args = Args(Request());

        Assert.Equal("expr:gte(t,n_forced*6)", After(args, "-force_key_frames"));
    }

    [Fact]
    public void A_height_alone_leaves_the_width_to_follow_the_aspect_ratio()
    {
        Assert.Equal(
            "w=iw:h='min(ih,1080)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            FfmpegCommand.ScaleOptions(maxWidth: null, maxHeight: 1080));
        Assert.Null(FfmpegCommand.ScaleOptions(null, null));
    }

    [Fact]
    public void A_decode_test_keeps_the_frame_on_the_device_so_a_silent_software_fallback_fails_it()
    {
        var args = FfmpegCommand.DecodeTest(EncoderBackend.Nvenc, VideoOutputCodec.H264, "/tmp/sample.mp4", DevicePath);

        Assert.NotNull(args);
        Assert.Equal("cuda", After(args, "-hwaccel_output_format"));
        Assert.Equal("scale_cuda=format=yuv420p", After(args, "-vf"));
        Assert.Null(FfmpegCommand.DecodeTest(EncoderBackend.Software, VideoOutputCodec.H264, "/tmp/sample.mp4", DevicePath));
    }

    private const string Fit1080 = "w=iw:h='min(ih,1080)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    private static TranscodeRequest DolbyVision(EncoderBackend backend = EncoderBackend.Software, bool accelerateDecode = false) =>
        Request(backend, accelerateDecode, maxHeight: 1080) with { ToneMap = true, DolbyVisionDevice = 1 };

    [Fact]
    public void A_dolby_vision_source_is_converted_by_libplacebo_on_the_vulkan_device_the_probe_chose()
    {
        var args = Args(DolbyVision());

        Assert.Equal("vulkan=dv:1", After(args, "-init_hw_device"));
        Assert.Equal("dv", After(args, "-filter_hw_device"));
        var chain = After(args, "-vf");
        Assert.Equal(
            $"libplacebo={Fit1080}:format=yuv420p:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv"
                + ":tonemapping=hable:peak_detect=0:apply_dolbyvision=1",
            chain);
        // One filter: no HDR10 curve, and no scaler ahead of it — libplacebo reads the colour, then sizes.
        Assert.DoesNotContain(",", chain.Replace("'min(ih,1080)'", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Equal("libx264", After(args, "-c:v"));
    }

    [Theory]
    [InlineData(ToneMapAlgorithm.Hable, "hable")]
    [InlineData(ToneMapAlgorithm.Reinhard, "reinhard")]
    [InlineData(ToneMapAlgorithm.Mobius, "mobius")]
    [InlineData(ToneMapAlgorithm.Bt2390, "bt.2390")]
    public void The_operator_s_curve_is_libplacebo_s_curve_of_the_same_name(ToneMapAlgorithm algorithm, string expected)
    {
        Assert.Contains(
            $":tonemapping={expected}:",
            FfmpegCommand.DolbyVisionChain(null, 1080, EncoderBackend.Software, algorithm),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Dolby_vision_beside_vaapi_leaves_the_filters_device_to_vaapi_and_uploads_the_converted_frame()
    {
        var args = Args(DolbyVision(EncoderBackend.Vaapi, accelerateDecode: true));

        // libplacebo opens the GPU itself here: the one filter device is the one VAAPI uploads to.
        Assert.Equal($"vaapi=va:{DevicePath}", After(args, "-init_hw_device"));
        Assert.Single(args, a => a == "-init_hw_device");
        Assert.Equal("va", After(args, "-filter_hw_device"));
        // Decoded on the GPU, but the frame comes down: libplacebo reads it from system memory.
        Assert.Equal("vaapi", After(args, "-hwaccel"));
        Assert.DoesNotContain("-hwaccel_output_format", args);
        var chain = After(args, "-vf");
        Assert.StartsWith("libplacebo=", chain, StringComparison.Ordinal);
        Assert.Contains(":format=nv12:", chain, StringComparison.Ordinal);
        Assert.EndsWith(",hwupload", chain, StringComparison.Ordinal);
    }

    [Fact]
    public void Dolby_vision_never_rides_the_device_pipeline_even_with_hardware_decode()
    {
        var request = DolbyVision(EncoderBackend.Nvenc, accelerateDecode: true);

        var args = Args(request);

        Assert.False(FfmpegCommand.UsesDevicePipeline(request, EncoderBackend.Nvenc));
        Assert.False(FfmpegCommand.UsesDevicePipeline(request with { ToneMap = false }, EncoderBackend.Nvenc));
        Assert.Equal("cuda", After(args, "-hwaccel"));
        Assert.DoesNotContain("-hwaccel_output_format", args);
        Assert.Equal("vulkan=dv:1", After(args, "-init_hw_device"));
        Assert.Contains(":format=yuv420p:", After(args, "-vf"), StringComparison.Ordinal);
        Assert.Equal("h264_nvenc", After(args, "-c:v"));
    }

    [Theory]
    [InlineData(EncoderBackend.Qsv)]
    [InlineData(EncoderBackend.Amf)]
    public void Dolby_vision_hands_nv12_to_the_encoders_that_take_it_from_system_memory(EncoderBackend backend)
    {
        var args = Args(DolbyVision(backend));

        Assert.Equal("vulkan=dv:1", After(args, "-init_hw_device"));
        Assert.Contains(":format=nv12:", After(args, "-vf"), StringComparison.Ordinal);
        Assert.DoesNotContain("hwupload", After(args, "-vf"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_software_retry_of_a_dolby_vision_plan_keeps_its_colour_conversion()
    {
        // A VAAPI attempt that never wrote a manifest is retried once in software: the same picture,
        // on the probe's own Vulkan device, and nothing of VAAPI's left in the argv.
        var args = Args(DolbyVision(EncoderBackend.Vaapi, accelerateDecode: true), EncoderBackend.Software);

        Assert.Equal("vulkan=dv:1", After(args, "-init_hw_device"));
        Assert.DoesNotContain("-hwaccel", args);
        var chain = After(args, "-vf");
        Assert.StartsWith("libplacebo=", chain, StringComparison.Ordinal);
        Assert.Contains(":format=yuv420p:", chain, StringComparison.Ordinal);
        Assert.DoesNotContain("hwupload", chain, StringComparison.Ordinal);
        Assert.Equal("libx264", After(args, "-c:v"));
    }

    [Fact]
    public void A_subtitle_burned_into_dolby_vision_is_drawn_on_the_converted_picture_not_the_base_layer()
    {
        var request = DolbyVision() with { BurnInSubtitleIndex = 21 };

        var args = Args(request);

        var converted = FfmpegCommand.DolbyVisionChain(null, null, EncoderBackend.Software, ToneMapAlgorithm.Hable);
        Assert.Equal(
            $"[0:v:0]{converted}[dv];[dv][0:21]overlay=eof_action=pass,scale={Fit1080},format=yuv420p[v]",
            After(args, "-filter_complex"));
        Assert.Equal("vulkan=dv:1", After(args, "-init_hw_device"));

        // The subtitle's own canvas is fitted to the frame here too, which the conversion leaves at its size.
        Assert.Equal(
            $"[0:21]scale=w=3840:h=2160:force_original_aspect_ratio=decrease[sub];[0:v:0]{converted}[dv];"
                + $"[dv][sub]overlay=x=(W-w)/2:y=(H-h)/2:eof_action=pass,scale={Fit1080},format=yuv420p[v]",
            After(Args(request with { SourceSize = (3840, 2160) }), "-filter_complex"));
    }

    [Fact]
    public void Without_a_vulkan_device_an_hdr_source_keeps_the_hdr10_curve()
    {
        var args = Args(Request(maxHeight: 1080) with { ToneMap = true });

        Assert.DoesNotContain("-init_hw_device", args);
        Assert.Contains(FfmpegCommand.ToneMapChain(ToneMapAlgorithm.Hable), After(args, "-vf"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_remux_of_a_dolby_vision_source_converts_nothing()
    {
        var args = Args(Request(videoCodec: "copy") with { DolbyVisionDevice = 0 });

        Assert.DoesNotContain("-init_hw_device", args);
        Assert.Equal("copy", After(args, "-c:v"));
    }

    [Fact]
    public void The_colour_test_names_only_an_index_and_converts_an_hdr_picture_as_a_transcode_would()
    {
        var args = FfmpegCommand.ColourTest(2);

        Assert.Equal("vulkan=dv:2", After(args, "-init_hw_device"));
        Assert.Contains("smpte2084", After(args, "-i"), StringComparison.Ordinal);
        Assert.StartsWith("libplacebo=", After(args, "-vf"), StringComparison.Ordinal);
        Assert.Contains(":apply_dolbyvision=1", After(args, "-vf"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_vaapi_colour_test_encodes_on_vaapi_with_libplacebo_opening_the_gpu_itself()
    {
        var args = FfmpegCommand.ColourVaapiTest(DevicePath);

        Assert.Equal($"vaapi=va:{DevicePath}", After(args, "-init_hw_device"));
        Assert.Single(args, a => a == "-init_hw_device");
        Assert.EndsWith(",hwupload", After(args, "-vf"), StringComparison.Ordinal);
        Assert.Equal("h264_vaapi", After(args, "-c:v"));
    }

    [Fact]
    public void The_vulkan_listing_is_asked_at_the_level_that_prints_the_devices_and_libplacebo_s_version()
    {
        var args = FfmpegCommand.VulkanListing();

        Assert.Equal("verbose", After(args, "-loglevel"));
        Assert.StartsWith("vulkan=", After(args, "-init_hw_device"), StringComparison.Ordinal);
        Assert.StartsWith("libplacebo", After(args, "-vf"), StringComparison.Ordinal);
    }
}
