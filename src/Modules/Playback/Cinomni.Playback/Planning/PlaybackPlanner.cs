using Cinomni.Library.Contracts;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Planning;

/// <summary>
/// The default plan decision: Direct Play when the client supports the container and every codec;
/// Remux when the picture can be copied (repackage, no re-encode) and at most the sound has to be
/// converted; Transcode when the video codec or the resolution is beyond the client, or the stream a
/// repackage is sent in cannot carry that codec (<see cref="StreamFormat"/>). Every check is recorded as a decision line so the plan is
/// fully explainable. A Transcode plan also picks an encoder backend from the
/// host's detected hardware, unless an operator turned hardware transcoding off
/// (<see cref="HardwareTranscodingOptions"/>); Direct Play and Remux never re-encode video, so they
/// carry <see cref="EncoderBackend.Software"/> with no acceleration reasons. When a hardware backend
/// is picked, the plan also records whether that backend can decode the source's own codec in
/// hardware, not just encode the output — the two are separate capabilities (see
/// <see cref="IEncoderBackendSelector"/>).
/// <para>
/// The viewer's own choices are inputs too, explained like the rest: a quality below the file's
/// converts it down to that rung's size and bitrate, an audio track other than the file's default
/// needs at least a repackage, and a picture subtitle can only be seen burned into the video.
/// </para>
/// <para>
/// So are the operator's (<see cref="TranscodingOptions"/>): a server-wide resolution or bitrate
/// ceiling the file is above forces a transcode; a transcode of an HDR source is tone-mapped to SDR;
/// HEVC is produced when the operator allows it, the client plays it and a hardware backend encodes
/// it; surround audio is folded to the channel count they set.
/// </para>
/// <para>
/// A transcode of a file that carries black bars inside its frame crops them out of the stream, so
/// surfaces the player cannot style (picture-in-picture, a phone's own full screen) show only the film.
/// </para>
/// </summary>
public sealed class PlaybackPlanner(
    IEncoderBackendSelector backendSelector,
    HardwareCapabilitiesCache hardwareCapabilities,
    ILiveOptions<HardwareTranscodingOptions> hardwareTranscoding,
    ILiveOptions<TranscodingOptions> transcoding)
    : IPlaybackPlanner
{
    private const string Ok = "ok";
    private const string Fail = "fail";
    private const string PictureAreaDecision = "pictureArea";

    /// <summary>7.1: with more, the AAC encoder refuses to start.</summary>
    private const int MostAacChannels = 8;

    public PlaybackPlan Plan(PlaybackSource source, ClientCapability capability, QualityStep? quality = null)
    {
        var options = transcoding.Current;
        var capabilities = hardwareCapabilities.Current;
        var decisions = new List<PlaybackDecision>();
        var reasons = new List<string>();

        var containerOk = Supports(capability.Containers, source.Container);
        decisions.Add(new PlaybackDecision(
            "container", Join(capability.Containers), source.Container, Verdict(containerOk)));

        var videoCodecOk = source.VideoCodec is null || Supports(capability.VideoCodecs, source.VideoCodec);
        decisions.Add(new PlaybackDecision(
            "videoCodec", Join(capability.VideoCodecs), source.VideoCodec ?? "none", Verdict(videoCodecOk)));
        if (!videoCodecOk)
        {
            reasons.Add($"video codec '{source.VideoCodec}' not supported");
        }

        var resolutionOk = capability.MaxHeight is not { } max || source.VideoHeight is not { } height || height <= max;
        decisions.Add(new PlaybackDecision(
            "videoHeight",
            capability.MaxHeight?.ToString() ?? "any",
            source.VideoHeight?.ToString() ?? "unknown",
            Verdict(resolutionOk)));
        if (!resolutionOk)
        {
            reasons.Add($"resolution {source.VideoHeight} exceeds client max {capability.MaxHeight}");
        }

        var unsupportedAudio = source.AudioCodecs.Where(c => !Supports(capability.AudioCodecs, c)).ToList();
        var audioOk = unsupportedAudio.Count == 0;
        decisions.Add(new PlaybackDecision(
            "audioCodec", Join(capability.AudioCodecs), Join(source.AudioCodecs), Verdict(audioOk)));
        foreach (var codec in unsupportedAudio)
        {
            reasons.Add($"audio codec '{codec}' not supported");
        }

        var qualityOk = quality is null || CheckQuality(source, quality, decisions, reasons);
        var serverOk = CheckServerCeilings(source, options, decisions, reasons);
        var burnIn = CheckImageSubtitle(source, options, capabilities, decisions, reasons);

        decisions.Add(new PlaybackDecision(
            "audioTrack", "file default", source.SelectedAudioIsDefault ? "file default" : "viewer's choice",
            Verdict(source.SelectedAudioIsDefault)));

        // The sound alone never costs the picture: what the client cannot play of it is converted on its own.
        var mustReencode = !videoCodecOk || !resolutionOk || !qualityOk || !serverOk || burnIn is not null;
        if (!mustReencode && containerOk && audioOk && source.SelectedAudioIsDefault)
        {
            return new PlaybackPlan(PlaybackMethod.DirectPlay, decisions, reasons, EncoderBackend.Software, [], DecodeAccelerated: false);
        }

        if (!mustReencode && StreamFormat.CanCopyVideo(source.VideoCodec))
        {
            return PlanRemux(source, options, containerOk, audioOk, decisions, reasons);
        }

        if (!mustReencode)
        {
            decisions.Add(new PlaybackDecision("streamVideo", StreamFormat.VideoCodecs, source.VideoCodec ?? "none", Fail));
            reasons.Add($"video codec '{source.VideoCodec}' cannot be repackaged into a stream");
        }

        return PlanTranscode(source, capability, quality, options, capabilities, decisions, reasons, burnIn, resolutionOk);
    }

    /// <summary>
    /// The picture is copied. The sound is too, unless the client does not play it or the stream cannot
    /// carry it: a browser that plays FLAC or Opus from a file does not play it from a transport stream,
    /// and nothing would say so but the silence.
    /// </summary>
    private static PlaybackPlan PlanRemux(
        PlaybackSource source,
        TranscodingOptions options,
        bool containerOk,
        bool audioOk,
        List<PlaybackDecision> decisions,
        List<string> reasons)
    {
        // Not re-encode reasons, but why a repackage is needed — recorded for the explanation.
        if (!containerOk)
        {
            reasons.Add($"container '{source.Container}' not supported (remux)");
        }
        else if (!source.SelectedAudioIsDefault)
        {
            reasons.Add("the chosen audio track is not the file's default (remux)");
        }

        var uncarried = source.AudioCodecs.Where(codec => !StreamFormat.CanCopyAudio(codec, source.VideoCodec)).ToList();
        if (audioOk)
        {
            foreach (var codec in uncarried)
            {
                decisions.Add(new PlaybackDecision("streamAudio", "aac", codec, Fail));
                reasons.Add($"audio codec '{codec}' cannot be repackaged into a stream");
            }
        }

        var convertAudio = !audioOk || uncarried.Count > 0;
        if (convertAudio)
        {
            reasons.Add("only the sound is converted, to AAC; the picture is copied as it is");
        }

        return new PlaybackPlan(
            PlaybackMethod.Remux, decisions, reasons, EncoderBackend.Software, [], DecodeAccelerated: false,
            AudioChannels: convertAudio ? FoldedChannels(source, options, reasons) : null,
            AudioConverted: convertAudio);
    }

    /// <summary>The channel count converted sound is folded to, or null to keep the source's.</summary>
    private static int? FoldedChannels(PlaybackSource source, TranscodingOptions options, List<string> reasons)
    {
        var channels = Math.Min(options.MaxAudioChannels ?? MostAacChannels, MostAacChannels);
        if (source.AudioChannels is not { } sourceChannels || sourceChannels <= channels)
        {
            return null;
        }

        reasons.Add($"audio is folded from {sourceChannels} to {channels} channels "
            + (options.MaxAudioChannels == channels ? "(server setting)" : "(the most AAC holds)"));
        return channels;
    }

    private PlaybackPlan PlanTranscode(
        PlaybackSource source,
        ClientCapability capability,
        QualityStep? quality,
        TranscodingOptions options,
        HardwareCapabilities capabilities,
        List<PlaybackDecision> decisions,
        List<string> reasons,
        int? burnIn,
        bool resolutionOk)
    {
        var codec = ChooseOutputCodec(capability, options, capabilities, reasons);
        var colour = PlanColour(source, options, capabilities, SelectBackend(source.VideoCodec, options, codec), decisions, reasons);
        var selection = colour.Selection;

        var streamCrop = StreamCrop(source, selection, colour.ToneMapped, burnIn, decisions, reasons);
        var softwareCap = SoftwareCap(source, selection.Backend, options, decisions, reasons);

        var audioChannels = FoldedChannels(source, options, reasons);
        return new PlaybackPlan(
            PlaybackMethod.Transcode,
            decisions,
            reasons,
            selection.Backend,
            selection.AccelerationReasons,
            selection.DecodeAccelerated,
            TargetMaxWidth: quality?.MaxWidth,
            TargetMaxHeight: Min(Min(Min(quality?.MaxHeight, resolutionOk ? null : capability.MaxHeight), options.MaxHeight), softwareCap),
            TargetBitrateKbps: Min(quality?.MaxBitrateKbps, options.MaxBitrateKbps),
            OutputCodec: codec,
            ToneMapped: colour.ToneMapped,
            BurnInSubtitleIndex: burnIn,
            AudioChannels: audioChannels,
            DolbyVisionDevice: colour.DolbyVisionDevice,
            StreamCrop: streamCrop);
    }

    /// <summary>How an HDR source is brought to SDR, and the backend that does it (see <see cref="PlanColour"/>).</summary>
    private sealed record ColourPlan(bool ToneMapped, int? DolbyVisionDevice, EncoderBackendSelection Selection);

    /// <summary>
    /// How an HDR source is brought to SDR. A Dolby Vision source is read from its own metadata on the
    /// Vulkan device the probe proved, whatever its profile: profile 5 gets its real colour, and a file
    /// whose profile was not read is no longer guessed at. Without that device, HDR10, HLG and Dolby Vision
    /// with an HDR10 base layer take the HDR10 curve, and profile 5 takes nothing — that curve reads PQ in
    /// a standard YCbCr space, which is what paints a profile 5 picture green or purple.
    /// <para>
    /// A VAAPI encode keeps the filters' device for its upload, so libplacebo has to open the GPU by
    /// itself beside it. When the probe saw that fail, the conversion moves to the CPU encoder rather
    /// than start on VAAPI, fail and fall back.
    /// </para>
    /// </summary>
    private static ColourPlan PlanColour(
        PlaybackSource source,
        TranscodingOptions options,
        HardwareCapabilities capabilities,
        EncoderBackendSelection selection,
        List<PlaybackDecision> decisions,
        List<string> reasons)
    {
        if (!source.IsHdr)
        {
            return new ColourPlan(false, null, selection);
        }

        var dolbyVisionSource = source.VideoRange == VideoRangeType.DoVi;
        if (dolbyVisionSource && options.ToneMapping && capabilities.DolbyVision is { } dolbyVision)
        {
            if (selection.Backend == EncoderBackend.Vaapi && !dolbyVision.WithVaapi)
            {
                selection = new EncoderBackendSelection(
                    EncoderBackend.Software,
                    [.. selection.AccelerationReasons,
                        "Dolby Vision colour could not be read beside a VAAPI encode on this host; this conversion runs on the CPU encoder"],
                    DecodeAccelerated: false);
            }

            var device = dolbyVision.Device;
            var profile = source.DolbyVisionProfile is { } number ? $"profile {number}" : "profile not read";
            decisions.Add(new PlaybackDecision("dynamicRange", "SDR", nameof(VideoRangeType.DoVi), Ok));
            decisions.Add(new PlaybackDecision("dolbyVisionColour", "read from its metadata", profile, Ok));
            reasons.Add($"the source is Dolby Vision ({profile}); its colour is interpreted from its metadata on {device} "
                + "and brought to SDR while it is converted"
                + (device.IsSoftware ? "; that device is the CPU, so the colour is right but the conversion is far slower than on a GPU" : string.Empty));
            return new ColourPlan(true, device.Index, selection);
        }

        var profile5 = dolbyVisionSource && source.DolbyVisionProfile == 5;
        var toneMap = options.ToneMapping && capabilities.ToneMapping && !profile5;
        decisions.Add(new PlaybackDecision("dynamicRange", "SDR", source.VideoRange?.ToString() ?? "HDR", Verdict(toneMap)));
        reasons.Add(profile5
            ? "the source is Dolby Vision profile 5, which has no HDR10 base layer; the HDR10 tone-mapping curve is not applied, because it would show the wrong colours. "
                + (options.ToneMapping
                    ? "This installation cannot interpret that colour (the Console's transcoding hardware panel says why)"
                    : "Tone mapping is off in settings, so that colour is not interpreted either")
            : !options.ToneMapping
                ? "the source is HDR and tone mapping is off in settings; colours may look washed out"
                : toneMap
                    ? $"the source is {source.VideoRange} HDR; it is tone-mapped to SDR while it is converted"
                    : "the source is HDR but this FFmpeg build has no tone-mapping filters; colours may look washed out");
        return new ColourPlan(toneMap, null, selection);
    }

    /// <summary>
    /// Whether a conversion crops away black bars the file carries, so the stream itself holds only the
    /// picture and every surface shows it that way — picture-in-picture and a phone's own full screen,
    /// which never see the player's crop, included. It is the frame that is being re-encoded anyway, so
    /// the crop costs nothing more. Not when a picture subtitle is burned in, which may sit in the bar;
    /// and not when the frames stay on the GPU, whose scaler does not crop: the player crops those.
    /// </summary>
    private static FrameCrop? StreamCrop(
        PlaybackSource source,
        EncoderBackendSelection selection,
        bool toneMap,
        int? burnIn,
        List<PlaybackDecision> decisions,
        List<string> reasons)
    {
        // The frame's size is what the crop is scaled from; without it there is nothing safe to crop to.
        if (source.PictureArea is not { } area || source.VideoWidth is not int frameWidth || source.VideoHeight is not int frameHeight)
        {
            return null;
        }

        if (burnIn is not null)
        {
            decisions.Add(new PlaybackDecision(PictureAreaDecision, "cropped", "whole", Fail));
            reasons.Add("the black bars the file carries are kept: the burned-in subtitle may sit in them");
            return null;
        }

        if (FfmpegCommand.FiltersOnDevice(selection.Backend, selection.DecodeAccelerated, toneMap, burnIn: false, crop: false))
        {
            decisions.Add(new PlaybackDecision(PictureAreaDecision, "cropped", "by the player", Ok));
            reasons.Add("the black bars the file carries are cropped by the player: the frames stay on the GPU, whose scaler does not crop");
            return null;
        }

        if (FfmpegCommand.EvenCrop(area) is not { } crop)
        {
            return null;
        }

        decisions.Add(new PlaybackDecision(PictureAreaDecision, "cropped", "in the stream", Ok));
        reasons.Add($"the black bars the file carries are cropped out of the stream, which holds only the {crop.Width}×{crop.Height} picture");
        return new FrameCrop(crop, frameWidth, frameHeight);
    }

    /// <summary>
    /// HEVC when the operator allows it, the client says it plays it, and a hardware backend on this
    /// host encodes it. Software x265 is too slow for a stream a viewer is waiting on, so without such a
    /// backend the transcode stays H.264 — explained, not silent.
    /// </summary>
    private VideoOutputCodec ChooseOutputCodec(
        ClientCapability capability, TranscodingOptions options, HardwareCapabilities capabilities, List<string> reasons)
    {
        if (options.OutputCodec != OutputCodecPreference.HevcWhenSupported)
        {
            return VideoOutputCodec.H264;
        }

        if (!Supports(capability.VideoCodecs, "hevc"))
        {
            reasons.Add("HEVC output is allowed but this client does not play HEVC; converting to H.264");
            return VideoOutputCodec.H264;
        }

        var hardwareHevc = hardwareTranscoding.Current.Enabled
            && capabilities.AvailableBackends.Any(b => capabilities.CanEncode(b, VideoOutputCodec.Hevc));
        if (!hardwareHevc)
        {
            reasons.Add("HEVC output is allowed but no hardware backend on this host encodes it; converting to H.264");
            return VideoOutputCodec.H264;
        }

        reasons.Add("converting to HEVC: the client plays it and the hardware encodes it, at a lower bitrate than H.264");
        return VideoOutputCodec.Hevc;
    }

    /// <summary>
    /// The ceiling a software transcode is held to, or null. Only a source taller than it is affected,
    /// and only on the CPU: a 4K HDR file converted there typically runs well under real time on the
    /// default limits, so it is brought down to a size that plays, and the plan says so and how to lift it.
    /// </summary>
    private static int? SoftwareCap(
        PlaybackSource source,
        EncoderBackend backend,
        TranscodingOptions options,
        List<PlaybackDecision> decisions,
        List<string> reasons)
    {
        if (backend != EncoderBackend.Software
            || options.SoftwareMaxHeight is not { } cap
            || source.VideoHeight is not { } height)
        {
            return null;
        }

        var fits = height <= cap;
        decisions.Add(new PlaybackDecision("softwareMaxHeight", cap.ToString(), height.ToString(), Verdict(fits)));
        if (fits)
        {
            return null;
        }

        reasons.Add($"converted on the CPU, which is held to {cap} lines so it keeps up with playback "
            + "(Software encoder maximum resolution); a hardware encoder is not held to it");
        return cap;
    }

    /// <summary>
    /// Whether the file is within the operator's server-wide ceilings. A bitrate the probe could not
    /// measure is not held against the file here — unlike a viewer's explicit choice, a server ceiling
    /// should not convert every file whose bitrate is unknown.
    /// </summary>
    private static bool CheckServerCeilings(
        PlaybackSource source, TranscodingOptions options, List<PlaybackDecision> decisions, List<string> reasons)
    {
        var ok = true;
        if (options.MaxHeight is { } maxHeight)
        {
            var heightOk = source.VideoHeight is not { } height || height <= maxHeight;
            decisions.Add(new PlaybackDecision(
                "serverMaxHeight", maxHeight.ToString(), source.VideoHeight?.ToString() ?? "unknown", Verdict(heightOk)));
            if (!heightOk)
            {
                reasons.Add($"resolution {source.VideoHeight} exceeds the server's maximum of {maxHeight}");
                ok = false;
            }
        }

        if (options.MaxBitrateKbps is { } maxKbps)
        {
            var sourceKbps = source.Bitrate is { } bits ? bits / 1000 : (long?)null;
            var bitrateOk = sourceKbps is not { } kbps || kbps <= maxKbps;
            decisions.Add(new PlaybackDecision(
                "serverMaxBitrate", $"{maxKbps} kbps", sourceKbps is { } known ? $"{known} kbps" : "unknown", Verdict(bitrateOk)));
            if (!bitrateOk)
            {
                reasons.Add($"the file's {sourceKbps} kbps exceeds the server's maximum of {maxKbps} kbps");
                ok = false;
            }
        }

        return ok;
    }

    /// <summary>
    /// The picture subtitle to burn in, or null. A browser cannot draw PGS or VobSub, so a viewer who
    /// picked one sees it only in a converted stream — when the operator allows that and the build has
    /// the overlay filter.
    /// </summary>
    private static int? CheckImageSubtitle(
        PlaybackSource source,
        TranscodingOptions options,
        HardwareCapabilities capabilities,
        List<PlaybackDecision> decisions,
        List<string> reasons)
    {
        if (source.ImageSubtitleIndex is not { } index)
        {
            return null;
        }

        var burn = options.BurnInImageSubtitles && capabilities.SubtitleOverlay;
        decisions.Add(new PlaybackDecision("imageSubtitle", "burn in", $"stream {index}", Verdict(burn)));
        reasons.Add(burn
            ? "the chosen subtitles are pictures the browser cannot draw; they are burned into the video"
            : "the chosen subtitles are pictures the browser cannot draw, and burning them in is "
                + (options.BurnInImageSubtitles ? "not possible with this FFmpeg build" : "turned off in settings"));
        return burn ? index : null;
    }

    /// <summary>
    /// Whether the file already fits the quality the viewer chose, recording both halves: its size
    /// against the rung's box, and its bitrate against the rung's. A bitrate the probe could not measure
    /// does not fit — the viewer asked for a ceiling, and only a conversion can promise one.
    /// </summary>
    private static bool CheckQuality(
        PlaybackSource source, QualityStep quality, List<PlaybackDecision> decisions, List<string> reasons)
    {
        var sizeOk = !quality.IsExceededBy(source.VideoWidth, source.VideoHeight);
        decisions.Add(new PlaybackDecision(
            "viewerQuality",
            $"{quality.MaxWidth}x{quality.MaxHeight}",
            $"{source.VideoWidth?.ToString() ?? "?"}x{source.VideoHeight?.ToString() ?? "?"}",
            Verdict(sizeOk)));
        if (!sizeOk)
        {
            reasons.Add($"viewer chose {quality.Id}: the picture is scaled down to fit {quality.MaxWidth}x{quality.MaxHeight}");
        }

        var sourceKbps = source.Bitrate is { } bits ? bits / 1000 : (long?)null;
        var bitrateOk = sourceKbps is { } kbps && kbps <= quality.MaxBitrateKbps;
        decisions.Add(new PlaybackDecision(
            "viewerBitrate",
            $"{quality.MaxBitrateKbps} kbps",
            sourceKbps is { } known ? $"{known} kbps" : "unknown",
            Verdict(bitrateOk)));
        if (!bitrateOk)
        {
            reasons.Add(sourceKbps is null
                ? $"viewer chose {quality.Id}: the file's bitrate is unknown, so it is converted to stay under {quality.MaxBitrateKbps} kbps"
                : $"viewer chose {quality.Id}: the file's {sourceKbps} kbps is above {quality.MaxBitrateKbps} kbps");
        }

        return sizeOk && bitrateOk;
    }

    private EncoderBackendSelection SelectBackend(string? sourceVideoCodec, TranscodingOptions options, VideoOutputCodec codec)
    {
        if (!hardwareTranscoding.Current.Enabled)
        {
            return new EncoderBackendSelection(
                EncoderBackend.Software,
                ["hardware transcoding is disabled by operator setting; transcoding uses software"],
                DecodeAccelerated: false);
        }

        return backendSelector.Select(hardwareCapabilities.Current, sourceVideoCodec, options, codec);
    }

    private static int? Min(int? a, int? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    private static bool Supports(IReadOnlyList<string> supported, string value) =>
        supported.Any(s => string.Equals(s, value, StringComparison.OrdinalIgnoreCase));

    private static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "none" : string.Join(",", values);

    private static string Verdict(bool ok) => ok ? Ok : Fail;
}
