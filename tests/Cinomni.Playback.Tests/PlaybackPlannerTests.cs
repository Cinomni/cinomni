using Cinomni.Library.Contracts;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Planning;

namespace Cinomni.Playback.Tests;

/// <summary>Pure unit tests for the explainable playback planner (no FFmpeg — decisions only).</summary>
public sealed class PlaybackPlannerTests
{
    private readonly HardwareCapabilitiesCache _hardwareCapabilities = new();
    private readonly MutableLiveOptions<HardwareTranscodingOptions> _hardwareTranscoding = new(new HardwareTranscodingOptions());
    private readonly MutableLiveOptions<TranscodingOptions> _transcoding = new(TranscodingOptions.Default);
    private readonly PlaybackPlanner _planner;

    public PlaybackPlannerTests() =>
        _planner = new PlaybackPlanner(new EncoderBackendSelector(), _hardwareCapabilities, _hardwareTranscoding, _transcoding);

    private static PlaybackSource Mkv(string videoCodec = "h264", int height = 1080, string audioCodec = "aac") =>
        new("matroska", videoCodec, height, [audioCodec]);

    private static ClientCapability Client(
        string[]? containers = null,
        string[]? video = null,
        string[]? audio = null,
        int? maxHeight = null) =>
        new(containers ?? ["matroska", "mp4"], video ?? ["h264"], audio ?? ["aac"], maxHeight);

    [Fact]
    public void Direct_play_when_container_and_codecs_are_supported()
    {
        var plan = _planner.Plan(Mkv(), Client());

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.Empty(plan.TranscodeReasons);
        Assert.Contains(plan.Decisions, d => d.Property == "container" && d.Verdict == "ok");
    }

    [Fact]
    public void Direct_play_never_selects_an_encoder_backend_even_when_hardware_is_available()
    {
        // No video is re-encoded, so a detected accelerator is irrelevant to this plan.
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi]));

        var plan = _planner.Plan(Mkv(), Client());

        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.Empty(plan.AccelerationReasons);
    }

    [Fact]
    public void Remux_when_only_the_container_is_unsupported()
    {
        // Client plays h264/aac but not the matroska container → repackage, no re-encode.
        var plan = _planner.Plan(Mkv(), Client(containers: ["mp4"]));

        Assert.Equal(PlaybackMethod.Remux, plan.Method);
        Assert.Contains(plan.Decisions, d => d.Property == "container" && d.Verdict == "fail");
        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.Empty(plan.AccelerationReasons);
    }

    [Fact]
    public void Transcode_when_a_video_codec_is_unsupported()
    {
        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("hevc"));
    }

    [Fact]
    public void Transcode_falls_back_to_software_when_no_hardware_backend_was_detected()
    {
        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.Contains(plan.AccelerationReasons, r => r.Contains("no hardware encoder backend"));
    }

    [Fact]
    public void Transcode_selects_the_detected_hardware_backend_and_explains_why()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Nvenc]));

        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Nvenc, plan.Backend);
        Assert.Contains(plan.AccelerationReasons, r => r.Contains("nvenc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Transcode_reports_decode_accelerated_when_the_selected_backend_can_decode_the_source_codec()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities(
            [EncoderBackend.Vaapi], [new DecodeCapability(EncoderBackend.Vaapi, "hevc")]));

        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Vaapi, plan.Backend);
        Assert.True(plan.DecodeAccelerated);
    }

    [Fact]
    public void Transcode_reports_decode_not_accelerated_when_the_backend_has_no_matching_decode_capability()
    {
        // Vaapi is detected for encode, but nothing here says it can decode hevc — a plausible split
        // on real hardware (see EncoderBackendSelectorTests for the pure decision this wraps).
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi]));

        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Vaapi, plan.Backend);
        Assert.False(plan.DecodeAccelerated);
    }

    [Fact]
    public void Direct_play_never_reports_decode_accelerated_even_when_the_backend_could_decode_the_source()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities(
            [EncoderBackend.Vaapi], [new DecodeCapability(EncoderBackend.Vaapi, "h264")]));

        var plan = _planner.Plan(Mkv(), Client());

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.False(plan.DecodeAccelerated);
    }

    [Fact]
    public void Transcode_uses_software_when_the_operator_disabled_hardware_transcoding()
    {
        // Hardware is detected, but the operator's switch overrides the selector entirely.
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi]));
        _hardwareTranscoding.Current = new HardwareTranscodingOptions { Enabled = false };

        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.Contains(plan.AccelerationReasons, r => r.Contains("disabled"));
    }

    [Fact]
    public void Transcode_when_resolution_exceeds_the_client_max()
    {
        var plan = _planner.Plan(Mkv(height: 2160), Client(maxHeight: 1080));

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("exceeds"));
        Assert.Contains(plan.Decisions, d => d.Property == "videoHeight" && d.Verdict == "fail");
    }

    [Theory]
    [InlineData("matroska")]
    [InlineData("mp4")]
    public void Sound_the_client_does_not_play_is_converted_without_touching_the_picture(string container)
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi]));

        var plan = _planner.Plan(new PlaybackSource(container, "h264", 1080, ["dts"]), Client(containers: ["mp4"], audio: ["aac"]));

        Assert.Equal(PlaybackMethod.Remux, plan.Method);
        Assert.True(plan.AudioConverted);
        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("dts"));
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("only the sound is converted", StringComparison.Ordinal));
    }

    // The client plays every one of these from a file. What the stream can carry is another matter, and
    // the ones it cannot played without a picture or without sound, with nothing to say so.
    [Theory]
    [InlineData("h264", "aac", PlaybackMethod.Remux, false)]
    [InlineData("h264", "mp3", PlaybackMethod.Remux, false)]
    [InlineData("h264", "eac3", PlaybackMethod.Remux, false)]
    [InlineData("h264", "flac", PlaybackMethod.Remux, true)]
    [InlineData("h264", "opus", PlaybackMethod.Remux, true)]
    [InlineData("h264", "vorbis", PlaybackMethod.Remux, true)]
    [InlineData("hevc", "aac", PlaybackMethod.Remux, false)]
    [InlineData("av1", "aac", PlaybackMethod.Remux, false)]
    [InlineData("av1", "opus", PlaybackMethod.Remux, true)]
    [InlineData("vp9", "mp3", PlaybackMethod.Remux, true)]
    [InlineData("vp8", "vorbis", PlaybackMethod.Transcode, false)]
    public void A_repackage_only_copies_what_its_stream_can_carry(string video, string audio, PlaybackMethod method, bool audioConverted)
    {
        var client = Client(
            containers: ["mp4", "webm"], video: ["h264", "hevc", "vp8", "vp9", "av1"],
            audio: ["aac", "mp3", "opus", "vorbis", "flac", "ac3", "eac3"]);

        var plan = _planner.Plan(Mkv(video, audioCodec: audio), client);

        Assert.Equal((method, audioConverted), (plan.Method, plan.AudioConverted));
        Assert.Equal(
            audioConverted, plan.Decisions.Any(d => d is { Property: "streamAudio", Verdict: "fail" } && d.Actual == audio));
    }

    [Theory]
    [InlineData("vp8", "vorbis")]
    [InlineData("vp9", "opus")]
    public void The_same_codecs_are_still_played_directly_from_a_file_the_client_opens(string video, string audio)
    {
        var plan = _planner.Plan(
            new PlaybackSource("webm", video, 1080, [audio]), Client(containers: ["mp4", "webm"], video: [video], audio: [audio]));

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
    }

    [Fact]
    public void Converted_sound_is_folded_to_the_servers_channels_and_copied_sound_is_not()
    {
        _transcoding.Current = TranscodingOptions.Default with { MaxAudioChannels = 2 };
        var surround = new PlaybackSource("matroska", "h264", 1080, ["dts"], AudioChannels: 6);

        Assert.Equal(2, _planner.Plan(surround, Client(containers: ["mp4"])).AudioChannels);
        Assert.Null(_planner.Plan(surround with { AudioCodecs = ["aac"] }, Client(containers: ["mp4"])).AudioChannels);
    }

    [Theory]
    [InlineData(8, null)]
    [InlineData(10, 8)]
    public void Converted_sound_never_has_more_channels_than_aac_holds(int source, int? folded) =>
        Assert.Equal(folded, _planner.Plan(
            new PlaybackSource("matroska", "h264", 1080, ["dts"], AudioChannels: source), Client(containers: ["mp4"])).AudioChannels);

    [Fact]
    public void The_plan_records_a_decision_for_every_property()
    {
        var plan = _planner.Plan(Mkv(), Client());

        var properties = plan.Decisions.Select(d => d.Property).ToList();
        Assert.Contains("container", properties);
        Assert.Contains("videoCodec", properties);
        Assert.Contains("videoHeight", properties);
        Assert.Contains("audioCodec", properties);
    }

    [Fact]
    public void The_plan_round_trips_through_json()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities(
            [EncoderBackend.Nvenc], [new DecodeCapability(EncoderBackend.Nvenc, "hevc")]));
        var plan = _planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"]));

        var restored = PlaybackPlan.FromJson(plan.ToJson());

        Assert.Equal(plan.Method, restored.Method);
        Assert.Equal(plan.Decisions.Count, restored.Decisions.Count);
        Assert.Equal(plan.TranscodeReasons, restored.TranscodeReasons);
        Assert.Equal(plan.Backend, restored.Backend);
        Assert.Equal(plan.AccelerationReasons, restored.AccelerationReasons);
        Assert.Equal(plan.DecodeAccelerated, restored.DecodeAccelerated);
        Assert.True(restored.DecodeAccelerated);
    }

    private static readonly QualityStep Q720 = QualityLadder.Steps.Single(s => s.Id == "720p");

    private static PlaybackSource Film(int width = 1920, int height = 1080, long? bitrate = 20_000_000, bool defaultAudio = true) =>
        new("matroska", "h264", height, ["aac"], width, bitrate, defaultAudio);

    [Fact]
    public void A_quality_below_the_file_transcodes_to_that_rungs_box_and_bitrate()
    {
        var plan = _planner.Plan(Film(), Client(), Q720);

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Equal((1280, 720, 4000), (plan.TargetMaxWidth, plan.TargetMaxHeight, plan.TargetBitrateKbps));
        Assert.Contains(plan.Decisions, d => d is { Property: "viewerQuality", Verdict: "fail" });
        Assert.Contains(plan.TranscodeReasons, r => r.StartsWith("viewer chose 720p", StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_that_already_fits_the_quality_plays_as_it_is()
    {
        var plan = _planner.Plan(Film(1280, 536, bitrate: 3_000_000), Client(), Q720);

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.Null(plan.TargetBitrateKbps);
        Assert.Contains(plan.Decisions, d => d is { Property: "viewerBitrate", Verdict: "ok" });
    }

    [Fact]
    public void A_wide_film_is_measured_by_its_width_as_well_as_its_height()
    {
        // 1920x800 is under 1080 lines but still far wider than the 720p box.
        var plan = _planner.Plan(Film(1920, 800, bitrate: 1_000_000), Client(), Q720);

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
    }

    [Fact]
    public void An_unknown_bitrate_cannot_promise_the_ceiling_so_it_transcodes()
    {
        var plan = _planner.Plan(Film(1280, 720, bitrate: null), Client(), Q720);

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Contains(plan.Decisions, d => d is { Property: "viewerBitrate", Actual: "unknown", Verdict: "fail" });
    }

    [Fact]
    public void An_audio_track_other_than_the_default_needs_a_remux_even_in_a_supported_container()
    {
        var plan = _planner.Plan(Film(defaultAudio: false), Client());

        Assert.Equal(PlaybackMethod.Remux, plan.Method);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("audio track", StringComparison.Ordinal));
    }

    [Fact]
    public void A_client_screen_ceiling_is_carried_as_the_transcode_target_height()
    {
        var plan = _planner.Plan(Mkv(height: 2160), Client(maxHeight: 1080));

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Equal(1080, plan.TargetMaxHeight);
        Assert.Null(plan.TargetMaxWidth);
    }

    [Fact]
    public void A_plan_saved_before_the_targets_existed_reads_them_as_uncapped()
    {
        var restored = PlaybackPlan.FromJson("""{"method":"Transcode","decisions":[],"transcodeReasons":[],"backend":"Software","accelerationReasons":[],"decodeAccelerated":false}""");

        Assert.Null(restored.TargetMaxHeight);
        Assert.Null(restored.TargetBitrateKbps);
    }

    [Theory]
    [InlineData(1920, 1080, new[] { "original", "1080p", "720p", "480p", "360p" })]
    [InlineData(1920, 800, new[] { "original", "1080p", "720p", "480p", "360p" })]
    [InlineData(1280, 720, new[] { "original", "720p", "480p", "360p" })]
    [InlineData(640, 360, new[] { "original", "360p" })]
    public void The_ladder_offers_the_rungs_the_picture_reaches(int width, int height, string[] expected)
    {
        Assert.Equal(expected, QualityLadder.OfferedFor(width, height).Select(q => q.Id));
    }

    [Fact]
    public void An_unknown_quality_id_is_reported_as_unknown_rather_than_guessed()
    {
        Assert.Null(QualityLadder.Find("original", out var original));
        Assert.True(original);
        Assert.Null(QualityLadder.Find("8k", out var unknown));
        Assert.False(unknown);
    }

    private static readonly HardwareCapabilities FullBuild = new([])
    {
        SoftwareHevc = true,
        ToneMapping = true,
        SubtitleOverlay = true,
    };

    [Fact]
    public void A_server_resolution_ceiling_the_file_is_above_forces_a_scaled_transcode()
    {
        _transcoding.Current = TranscodingOptions.Default with { MaxHeight = 1080 };

        var plan = _planner.Plan(Mkv(height: 2160), Client());

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Equal(1080, plan.TargetMaxHeight);
        Assert.Contains(plan.Decisions, d => d is { Property: "serverMaxHeight", Verdict: "fail" });
    }

    [Fact]
    public void A_server_bitrate_ceiling_does_not_convert_a_file_whose_bitrate_is_unknown()
    {
        _transcoding.Current = TranscodingOptions.Default with { MaxBitrateKbps = 8000 };

        Assert.Equal(PlaybackMethod.DirectPlay, _planner.Plan(Film(bitrate: null), Client()).Method);
        var capped = _planner.Plan(Film(bitrate: 30_000_000), Client());
        Assert.Equal(PlaybackMethod.Transcode, capped.Method);
        Assert.Equal(8000, capped.TargetBitrateKbps);
    }

    [Fact]
    public void An_hdr_source_is_tone_mapped_when_it_is_transcoded_and_the_build_can()
    {
        _hardwareCapabilities.Publish(FullBuild);
        var hdr = new PlaybackSource("matroska", "hevc", 2160, ["aac"], 3840, VideoRange: VideoRangeType.DoVi);

        var plan = _planner.Plan(hdr, Client(video: ["h264"]));

        Assert.True(plan.ToneMapped);
        Assert.Contains(plan.Decisions, d => d is { Property: "dynamicRange", Actual: "DoVi", Verdict: "ok" });
    }

    [Fact]
    public void Dolby_vision_profile_5_is_not_tone_mapped_with_the_hdr10_curve()
    {
        _hardwareCapabilities.Publish(FullBuild);
        var profile5 = new PlaybackSource(
            "matroska", "hevc", 2160, ["aac"], 3840, VideoRange: VideoRangeType.DoVi, DolbyVisionProfile: 5);

        var plan = _planner.Plan(profile5, Client(video: ["h264"]));

        Assert.False(plan.ToneMapped);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("profile 5", StringComparison.Ordinal));
        Assert.Contains(plan.Decisions, d => d is { Property: "dynamicRange", Actual: "DoVi", Verdict: "fail" });
    }

    private static readonly VulkanDevice Gpu = new(1, "AMD Radeon RX 7800 XT", "discrete");

    private static PlaybackSource DolbyVisionFilm(int? profile) =>
        new("matroska", "hevc", 2160, ["aac"], 3840, VideoRange: VideoRangeType.DoVi, DolbyVisionProfile: profile);

    [Fact]
    public void Dolby_vision_profile_5_is_read_from_its_metadata_where_the_probe_proved_a_vulkan_device()
    {
        _hardwareCapabilities.Publish(FullBuild with { DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: false) });

        var plan = _planner.Plan(DolbyVisionFilm(profile: 5), Client(video: ["h264"]));

        Assert.True(plan.ToneMapped);
        Assert.Equal(1, plan.DolbyVisionDevice);
        Assert.Contains(plan.Decisions, d => d is { Property: "dynamicRange", Actual: "DoVi", Verdict: "ok" });
        Assert.Contains(plan.Decisions, d => d is { Property: "dolbyVisionColour", Actual: "profile 5", Verdict: "ok" });
        Assert.Contains(plan.TranscodeReasons, r => r.Contains(
            "its colour is interpreted from its metadata on AMD Radeon RX 7800 XT (discrete)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.TranscodeReasons, r => r.Contains("cannot interpret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(7)]
    [InlineData(null)]
    public void Every_dolby_vision_profile_and_an_unread_one_is_read_from_its_metadata_too(int? profile)
    {
        // An unread profile was taken for HDR10, which is right for 7 and 8 and wrong for 5: with the
        // metadata read, nothing is guessed.
        _hardwareCapabilities.Publish(FullBuild with { DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: false) });

        var plan = _planner.Plan(DolbyVisionFilm(profile), Client(video: ["h264"]));

        Assert.Equal(1, plan.DolbyVisionDevice);
        Assert.Contains(plan.Decisions, d => d is { Property: "dolbyVisionColour", Verdict: "ok" }
            && d.Actual == (profile is { } p ? $"profile {p}" : "profile not read"));
    }

    [Fact]
    public void Hdr10_keeps_the_hdr10_curve_even_where_dolby_vision_could_be_read()
    {
        _hardwareCapabilities.Publish(FullBuild with { DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: false) });
        var hdr10 = new PlaybackSource("matroska", "hevc", 2160, ["aac"], VideoRange: VideoRangeType.Hdr10);

        var plan = _planner.Plan(hdr10, Client(video: ["h264"]));

        Assert.True(plan.ToneMapped);
        Assert.Null(plan.DolbyVisionDevice);
        Assert.DoesNotContain(plan.Decisions, d => d.Property == "dolbyVisionColour");
    }

    [Fact]
    public void A_cpu_vulkan_device_reads_the_colour_and_the_plan_says_it_is_slow()
    {
        var llvmpipe = new VulkanDevice(0, "llvmpipe (LLVM 20.1.2, 256 bits)", "software");
        _hardwareCapabilities.Publish(FullBuild with { DolbyVision = new DolbyVisionCapability(llvmpipe, WithVaapi: false) });

        var plan = _planner.Plan(DolbyVisionFilm(profile: 5), Client(video: ["h264"]));

        Assert.Equal(0, plan.DolbyVisionDevice);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("far slower than on a GPU", StringComparison.Ordinal));
    }

    [Fact]
    public void Dolby_vision_with_tone_mapping_off_is_not_converted()
    {
        _hardwareCapabilities.Publish(FullBuild with { DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: false) });
        _transcoding.Current = TranscodingOptions.Default with { ToneMapping = false };

        var plan = _planner.Plan(DolbyVisionFilm(profile: 5), Client(video: ["h264"]));

        Assert.False(plan.ToneMapped);
        Assert.Null(plan.DolbyVisionDevice);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("Tone mapping is off", StringComparison.Ordinal));
    }

    [Fact]
    public void Dolby_vision_moves_to_the_cpu_encoder_where_it_could_not_be_read_beside_vaapi()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi])
        {
            ToneMapping = true,
            DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: false),
        });

        var plan = _planner.Plan(DolbyVisionFilm(profile: 5), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Software, plan.Backend);
        Assert.False(plan.DecodeAccelerated);
        Assert.Equal(1, plan.DolbyVisionDevice);
        Assert.Contains(plan.AccelerationReasons, r => r.Contains("beside a VAAPI encode", StringComparison.Ordinal));
    }

    [Fact]
    public void Dolby_vision_stays_on_vaapi_where_the_probe_saw_it_work_there()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi])
        {
            ToneMapping = true,
            DolbyVision = new DolbyVisionCapability(Gpu, WithVaapi: true),
        });

        var plan = _planner.Plan(DolbyVisionFilm(profile: 5), Client(video: ["h264"]));

        Assert.Equal(EncoderBackend.Vaapi, plan.Backend);
        Assert.Equal(1, plan.DolbyVisionDevice);
    }

    [Fact]
    public void A_plan_persisted_before_dolby_vision_was_read_reads_back_as_no_such_conversion()
    {
        var plan = PlaybackPlan.FromJson("""{"method":"Transcode","decisions":[],"transcodeReasons":[],"backend":"Software","accelerationReasons":[],"decodeAccelerated":false,"toneMapped":true}""");

        Assert.Null(plan.DolbyVisionDevice);
        var withDevice = (plan with { DolbyVisionDevice = 2 }).ToJson();
        Assert.Equal(2, PlaybackPlan.FromJson(withDevice).DolbyVisionDevice);
    }

    [Fact]
    public void An_hdr_source_without_tone_mapping_filters_is_converted_and_the_washed_out_colours_explained()
    {
        _hardwareCapabilities.Publish(FullBuild with { ToneMapping = false });
        var hdr = new PlaybackSource("matroska", "hevc", 2160, ["aac"], VideoRange: VideoRangeType.Hdr10);

        var plan = _planner.Plan(hdr, Client(video: ["h264"]));

        Assert.False(plan.ToneMapped);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("washed out", StringComparison.Ordinal));
    }

    private static readonly PixelRect Scope = new(0, 138, 1920, 804);

    private static PlaybackSource Letterboxed(string videoCodec = "hevc", VideoRangeType? range = null, int? imageSubtitle = null) =>
        new("matroska", videoCodec, 1080, ["aac"], 1920, VideoRange: range, ImageSubtitleIndex: imageSubtitle, PictureArea: Scope);

    [Fact]
    public void A_conversion_crops_black_bars_the_file_carries_out_of_the_stream()
    {
        var plan = _planner.Plan(Letterboxed(), Client(video: ["h264"]));

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Equal(new FrameCrop(Scope, 1920, 1080), plan.StreamCrop);
        Assert.Contains(plan.Decisions, d => d is { Property: "pictureArea", Actual: "in the stream", Verdict: "ok" });
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("cropped out of the stream", StringComparison.Ordinal));
        Assert.Equal(new StreamCropView(0, 138, 1920, 804), plan.ToView().StreamCrop);
    }

    [Fact]
    public void A_crop_in_the_stream_lands_on_even_pixels()
    {
        var odd = Letterboxed() with { PictureArea = new PixelRect(1, 139, 1917, 801) };

        var plan = _planner.Plan(odd, Client(video: ["h264"]));

        Assert.Equal(new PixelRect(2, 140, 1916, 800), plan.StreamCrop?.Picture);
    }

    [Fact]
    public void A_frame_of_unknown_size_is_not_cropped_in_the_stream()
    {
        // The crop is scaled from the frame; a frame of no known size gives nothing safe to scale from.
        var plan = _planner.Plan(Letterboxed() with { VideoWidth = null }, Client(video: ["h264"]));

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Null(plan.StreamCrop);
    }

    /// <summary>A 2.39:1 film stored as UHD, cropped by every ceiling a conversion can have.</summary>
    [Theory]
    [InlineData(null, null, null, 1920, 800)] // the software encoder's own 1080-line cap
    [InlineData(720, null, null, 1280, 532)] // the server's maximum resolution
    [InlineData(null, 480, null, 852, 354)] // the client's screen
    [InlineData(null, null, "720p", 1280, 532)] // a quality rung, which also caps the width
    public void A_cropped_stream_comes_out_no_larger_than_its_frame_would_have(
        int? serverMaxHeight, int? clientMaxHeight, string? quality, int width, int height)
    {
        _transcoding.Current = TranscodingOptions.Default with { MaxHeight = serverMaxHeight };
        var uhd = new PlaybackSource(
            "matroska", "hevc", 2160, ["aac"], 3840, PictureArea: new PixelRect(0, 280, 3840, 1600));
        var rung = quality is null ? null : QualityLadder.Steps.Single(s => s.Id == quality);

        var plan = _planner.Plan(uhd, Client(video: ["h264"], maxHeight: clientMaxHeight), rung);
        var args = FfmpegCommand.Transcode(
            new TranscodeRequest(
                "/lib/film.mkv", "/tx/session", "libx264", "aac", plan.Backend, plan.DecodeAccelerated, 1, null,
                plan.TargetMaxWidth, plan.TargetMaxHeight, plan.TargetBitrateKbps) { Crop = plan.StreamCrop },
            plan.Backend,
            segmentSeconds: 6,
            "/dev/dri/renderD128");

        var chain = args[args.ToList().IndexOf("-vf") + 1];
        Assert.StartsWith($"crop=3840:1600:0:280,scale={width}:{height},", chain, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_played_as_is_or_repackaged_is_never_cropped_in_the_stream()
    {
        // Nothing is re-encoded, so there is no frame to crop: the player does it.
        var direct = _planner.Plan(Letterboxed(videoCodec: "h264"), Client());
        var remux = _planner.Plan(Letterboxed(videoCodec: "h264"), Client(containers: ["mp4"]));

        Assert.Equal(PlaybackMethod.DirectPlay, direct.Method);
        Assert.Equal(PlaybackMethod.Remux, remux.Method);
        Assert.Null(direct.StreamCrop);
        Assert.Null(remux.StreamCrop);
        Assert.DoesNotContain(direct.Decisions, d => d.Property == "pictureArea");
    }

    [Fact]
    public void A_burned_in_subtitle_keeps_the_frame_whole()
    {
        _hardwareCapabilities.Publish(FullBuild);

        var plan = _planner.Plan(Letterboxed(videoCodec: "h264", imageSubtitle: 4), Client());

        Assert.Equal(4, plan.BurnInSubtitleIndex);
        Assert.Null(plan.StreamCrop);
        Assert.Contains(plan.Decisions, d => d is { Property: "pictureArea", Actual: "whole", Verdict: "fail" });
    }

    [Fact]
    public void Frames_that_stay_on_the_gpu_are_left_for_the_player_to_crop()
    {
        _hardwareCapabilities.Publish(new HardwareCapabilities(
            [EncoderBackend.Vaapi], [new DecodeCapability(EncoderBackend.Vaapi, "hevc")]));

        var plan = _planner.Plan(Letterboxed(), Client(video: ["h264"]));

        Assert.True(plan.DecodeAccelerated);
        Assert.Null(plan.StreamCrop);
        Assert.Contains(plan.Decisions, d => d is { Property: "pictureArea", Actual: "by the player" });
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("cropped by the player", StringComparison.Ordinal));
    }

    [Fact]
    public void A_hardware_conversion_already_filtering_in_system_memory_crops_there()
    {
        // Tone mapping already brings the frame down from the GPU; the crop rides along at no extra cost.
        _hardwareCapabilities.Publish(new HardwareCapabilities(
            [EncoderBackend.Vaapi], [new DecodeCapability(EncoderBackend.Vaapi, "hevc")]) { ToneMapping = true });

        var plan = _planner.Plan(Letterboxed(range: VideoRangeType.Hdr10), Client(video: ["h264"]));

        Assert.True(plan.ToneMapped);
        Assert.Equal(Scope, plan.StreamCrop?.Picture);
    }

    [Fact]
    public void A_stream_crop_round_trips_through_json()
    {
        var plan = _planner.Plan(Letterboxed(), Client(video: ["h264"]));

        var restored = PlaybackPlan.FromJson(plan.ToJson());

        Assert.Equal(new FrameCrop(Scope, 1920, 1080), restored.StreamCrop);
        Assert.Null(PlaybackPlan.FromJson(_planner.Plan(Mkv(videoCodec: "hevc"), Client(video: ["h264"])).ToJson()).StreamCrop);
    }

    [Fact]
    public void An_hdr_source_played_as_is_is_left_to_the_client()
    {
        _hardwareCapabilities.Publish(FullBuild);
        var hdr = new PlaybackSource("matroska", "hevc", 2160, ["aac"], VideoRange: VideoRangeType.Hdr10);

        var plan = _planner.Plan(hdr, Client(video: ["hevc"]));

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.False(plan.ToneMapped);
    }

    [Fact]
    public void A_picture_subtitle_the_viewer_picked_is_burned_in_with_a_transcode()
    {
        _hardwareCapabilities.Publish(FullBuild);

        var plan = _planner.Plan(Film() with { ImageSubtitleIndex = 21 }, Client());

        Assert.Equal(PlaybackMethod.Transcode, plan.Method);
        Assert.Equal(21, plan.BurnInSubtitleIndex);
    }

    [Fact]
    public void A_picture_subtitle_is_not_burned_in_when_the_operator_turned_it_off()
    {
        _hardwareCapabilities.Publish(FullBuild);
        _transcoding.Current = TranscodingOptions.Default with { BurnInImageSubtitles = false };

        var plan = _planner.Plan(Film() with { ImageSubtitleIndex = 21 }, Client());

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.Null(plan.BurnInSubtitleIndex);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("turned off in settings", StringComparison.Ordinal));
    }

    [Fact]
    public void Hevc_is_produced_only_when_allowed_played_by_the_client_and_encoded_in_hardware()
    {
        _transcoding.Current = TranscodingOptions.Default with { OutputCodec = OutputCodecPreference.HevcWhenSupported };
        _hardwareCapabilities.Publish(new HardwareCapabilities([EncoderBackend.Vaapi])
        {
            EncodableCodecs = [new EncodeCapability(EncoderBackend.Vaapi, VideoOutputCodec.H264), new EncodeCapability(EncoderBackend.Vaapi, VideoOutputCodec.Hevc)],
        });

        var hevc = _planner.Plan(Film(height: 2160, width: 3840), Client(video: ["h264", "hevc"], maxHeight: 1080));
        var h264Client = _planner.Plan(Film(height: 2160, width: 3840), Client(video: ["h264"], maxHeight: 1080));

        Assert.Equal(VideoOutputCodec.Hevc, hevc.OutputCodec);
        Assert.Equal(EncoderBackend.Vaapi, hevc.Backend);
        Assert.Equal(VideoOutputCodec.H264, h264Client.OutputCodec);
    }

    [Fact]
    public void Hevc_is_not_produced_by_software_x265_for_a_waiting_viewer()
    {
        _transcoding.Current = TranscodingOptions.Default with { OutputCodec = OutputCodecPreference.HevcWhenSupported };
        _hardwareCapabilities.Publish(FullBuild);

        var plan = _planner.Plan(Film(height: 2160, width: 3840), Client(video: ["h264", "hevc"], maxHeight: 1080));

        Assert.Equal(VideoOutputCodec.H264, plan.OutputCodec);
        Assert.Contains(plan.TranscodeReasons, r => r.Contains("no hardware backend on this host encodes it", StringComparison.Ordinal));
    }

    [Fact]
    public void Surround_audio_is_folded_to_the_operators_channel_count_only_when_it_has_more()
    {
        _transcoding.Current = TranscodingOptions.Default with { MaxAudioChannels = 2 };

        var surround = _planner.Plan(Film() with { AudioChannels = 6 }, Client(video: ["vp9"]));
        var stereo = _planner.Plan(Film() with { AudioChannels = 2 }, Client(video: ["vp9"]));

        Assert.Equal(2, surround.AudioChannels);
        Assert.Null(stereo.AudioChannels);
    }

    /// <summary>A settable <see cref="ILiveOptions{TOptions}"/> stand-in — no SettingsCache/IConfiguration needed for a pure test.</summary>
    private sealed class MutableLiveOptions<TOptions>(TOptions initial) : ILiveOptions<TOptions>
        where TOptions : class
    {
        public TOptions Current { get; set; } = initial;
    }
}
