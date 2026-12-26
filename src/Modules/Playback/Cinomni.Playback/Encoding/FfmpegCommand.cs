using System.Globalization;
using Cinomni.Playback.Contracts;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// Builds FFmpeg's argv for a transcode, and for the probe's hardware tests, as a pure function — no
/// process, no disk — so every pipeline shape is unit-tested by the argv it produces.
/// <para>
/// Every value that reaches the argv is a path the caller already confined, an integer, or text picked
/// from a closed switch over an enum. There is no free string from a request or a setting.
/// </para>
/// <para>
/// A frame travels one of two ways. It stays on the device from decode to encode (the <b>device</b>
/// pipeline) only when nothing needs it in system memory; tone mapping and burning in a subtitle both
/// do, so either one decodes in software (or downloads, for backends that decode to system memory
/// anyway) and filters there, then hands the result to the encoder — uploading it first for VAAPI.
/// </para>
/// <para>
/// Dolby Vision is the one conversion that runs on a Vulkan device: libplacebo reads the colour from the
/// file's own metadata (the RPU), which no system-memory filter can, and brings it to SDR in the same pass.
/// </para>
/// </summary>
public static class FfmpegCommand
{
    public const string ManifestName = "manifest.m3u8";
    public const string InitSegmentName = "init.mp4";

    /// <summary>The name the argv gives the Vulkan device a Dolby Vision conversion runs on.</summary>
    private const string VulkanDeviceName = "dv";

    /// <summary>
    /// A frame like an HDR source's — 10-bit, BT.2020, PQ — for the libplacebo tests. A generated
    /// picture carries no Dolby Vision metadata, so what the test proves is that libplacebo starts and
    /// converts on that device; the version check proves the metadata is read right.
    /// </summary>
    private const string HdrTestPicture =
        "testsrc2=s=320x240:r=25:d=0.12,format=yuv420p10le,"
        + "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv";

    /// <summary>The FFmpeg encoder for a backend and an output codec — a closed switch, never a string from outside.</summary>
    public static string EncoderName(EncoderBackend backend, VideoOutputCodec codec) => (backend, codec) switch
    {
        (EncoderBackend.Vaapi, VideoOutputCodec.Hevc) => "hevc_vaapi",
        (EncoderBackend.Vaapi, _) => "h264_vaapi",
        (EncoderBackend.Qsv, VideoOutputCodec.Hevc) => "hevc_qsv",
        (EncoderBackend.Qsv, _) => "h264_qsv",
        (EncoderBackend.Nvenc, VideoOutputCodec.Hevc) => "hevc_nvenc",
        (EncoderBackend.Nvenc, _) => "h264_nvenc",
        (EncoderBackend.Amf, VideoOutputCodec.Hevc) => "hevc_amf",
        (EncoderBackend.Amf, _) => "h264_amf",
        (_, VideoOutputCodec.Hevc) => "libx265",
        _ => "libx264",
    };

    /// <summary>
    /// Whether a transcode keeps its frames on the device from decode to encode. Only when the plan asked
    /// for hardware decode, nothing needs the frame in system memory, and the backend has a scaler of its
    /// own: QSV and AMF are decoded to system memory in this pipeline, so they filter in software anyway.
    /// </summary>
    public static bool UsesDevicePipeline(TranscodeRequest request, EncoderBackend backend) =>
        request.DolbyVisionDevice is null
        && FiltersOnDevice(
            backend, request.AccelerateDecode, request.ToneMap, request.BurnInSubtitleIndex is not null, request.Crop is not null);

    /// <summary>
    /// The rule behind <see cref="UsesDevicePipeline(TranscodeRequest, EncoderBackend)"/>, for a plan that
    /// has not built its request yet. Tone mapping (Dolby Vision's included), a burned-in subtitle and a
    /// crop each need the frame in system memory: the device scalers (<c>scale_vaapi</c>,
    /// <c>scale_cuda</c>) do none of them.
    /// </summary>
    public static bool FiltersOnDevice(EncoderBackend backend, bool accelerateDecode, bool toneMap, bool burnIn, bool crop) =>
        accelerateDecode
        && !toneMap
        && !burnIn
        && !crop
        && backend is EncoderBackend.Vaapi or EncoderBackend.Nvenc;

    /// <summary>
    /// The largest rectangle inside <paramref name="area"/> whose edges fall on even pixels, which a 4:2:0
    /// frame needs to be cropped cleanly: at most a pixel goes from each edge, never one more of the bar.
    /// Null when nothing usable is left.
    /// </summary>
    public static PixelRect? EvenCrop(PixelRect area)
    {
        if (area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0)
        {
            return null;
        }

        var left = RoundUpToEven(area.X);
        var top = RoundUpToEven(area.Y);
        var right = RoundDownToEven(area.X + area.Width);
        var bottom = RoundDownToEven(area.Y + area.Height);
        return right - left >= 2 && bottom - top >= 2
            ? new PixelRect(left, top, right - left, bottom - top)
            : null;
    }

    /// <summary>
    /// The size a cropped picture is scaled to: the scale its whole frame would have been brought to by
    /// the box, never more than 1, applied to the picture, on even pixels. Null when nothing caps the
    /// size or the frame already fits, and the crop is left at its own size. A box fitted to the cropped
    /// picture instead would let a height cap widen it: 1600 rows of a 3840×1600 film fitted into 1080
    /// make it 2592 wide, where its UHD frame would have become 1920.
    /// </summary>
    public static (int Width, int Height)? CroppedSize(FrameCrop crop, int? maxWidth, int? maxHeight)
    {
        // The scale as a fraction, compared and applied in whole numbers: no rounding error at the edges.
        long numerator = 1;
        long denominator = 1;
        if (maxWidth is int width && (long)width * denominator < numerator * crop.FrameWidth)
        {
            (numerator, denominator) = (width, crop.FrameWidth);
        }

        if (maxHeight is int height && (long)height * denominator < numerator * crop.FrameHeight)
        {
            (numerator, denominator) = (height, crop.FrameHeight);
        }

        if (numerator >= denominator)
        {
            return null;
        }

        var scaledWidth = Math.Max(2, RoundDownToEven((int)(crop.Picture.Width * numerator / denominator)));
        var scaledHeight = Math.Max(2, RoundDownToEven((int)(crop.Picture.Height * numerator / denominator)));
        return (scaledWidth, scaledHeight);
    }

    /// <summary>
    /// How far before its start a pass that carries a copy on begins to decode. A transport stream has no
    /// index of its keyframes, so FFmpeg can land just after the one it needed and wait for the next: the
    /// gap, as long as the distance between keyframes, is then filled by repeating one frame. Ten seconds
    /// is the longest distance the common encoders use by default.
    /// </summary>
    internal const double CarryOnMarginSeconds = 15;

    /// <summary>
    /// How far past the keyframe it is to start at a copy is told to seek. Where a container is not sought
    /// by presentation time (Matroska), FFmpeg takes 3/23 of a second off a seek in a video with reordered
    /// frames: asked for the keyframe itself it began at the one before, silently, seconds earlier.
    /// </summary>
    internal const double PastKeyframeSeconds = 0.2;

    /// <summary>
    /// What a copied picture needs to be playable from where the stream begins. Many films have open groups
    /// of pictures: every keyframe but the first is followed by frames shown before it, which refer to the
    /// group before.
    /// </summary>
    private static List<string> CopyFilters(TranscodeRequest request)
    {
        var filters = new List<string>();
        if (Copies(request, "h264") && !request.Fmp4Segments)
        {
            // What a decoder needs to begin is written before every keyframe. FFmpeg writes it only before
            // the kind such a film has one of, at its start: a stream begun elsewhere could not be read.
            filters.AddRange(["h264_mp4toannexb", "dump_extra=freq=keyframe"]);
        }

        if (request.StartSeconds > 0)
        {
            // The frames shown before the keyframe the stream begins with refer to pictures it does not
            // hold. FFmpeg conceals them; a browser stops at the first with a decoding error.
            filters.Add(@"noise=drop='lt(pts\,startpts)'");
        }

        return filters;
    }

    private static bool Copies(TranscodeRequest request, string codec) =>
        string.Equals(request.CopiedVideo, codec, StringComparison.OrdinalIgnoreCase);

    private static int RoundUpToEven(int value) => value + (value & 1);

    private static int RoundDownToEven(int value) => value - (value & 1);

    /// <summary>The full argv of a transcode or remux to HLS, run by <paramref name="backend"/> (the planned one, or software on the retry).</summary>
    public static IReadOnlyList<string> Transcode(
        TranscodeRequest request, EncoderBackend backend, int segmentSeconds, string vaapiDevicePath)
    {
        var copy = request.VideoCodec == "copy";
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error" };
        var device = !copy && UsesDevicePipeline(request, backend);

        if (!copy)
        {
            args.AddRange(InputOptions(backend, device, request.AccelerateDecode, vaapiDevicePath));
            if (request.DolbyVisionDevice is { } vulkan && backend != EncoderBackend.Vaapi)
            {
                // VAAPI keeps the filters' device for the upload to its encoder, so there libplacebo opens
                // the GPU itself. Everywhere else the probe's device is named, by its index only.
                args.AddRange(VulkanDevice(vulkan));
            }
        }

        args.Add("-nostdin");

        var carriesOn = request.VideoOnly && request.StartSeconds > 0;
        var (seek, discard) = Seek(request, copy, carriesOn);
        if (seek > 0)
        {
            // An input option: FFmpeg seeks the file before decoding, and the output starts at zero.
            args.AddRange(["-ss", seek.ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        args.Add("-i");
        args.Add(request.InputPath);
        if (discard > 0)
        {
            // An output option here: what is read before the start is thrown away, frame by frame.
            args.AddRange(["-ss", discard.ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        AddVideo(args, request, backend, copy, device, segmentSeconds);
        if (request.VideoOnly)
        {
            args.Add("-an");
        }
        else
        {
            AddAudio(args, request);
        }

        if (request.TimestampOffsetSeconds > 0 && double.IsFinite(request.TimestampOffsetSeconds))
        {
            args.AddRange(["-output_ts_offset", request.TimestampOffsetSeconds.ToString("0.######", CultureInfo.InvariantCulture)]);
        }

        AddHls(args, request, segmentSeconds);
        if (carriesOn)
        {
            // The sound is read and dropped. FFmpeg 6 counts a seek in a transport stream from zero, not
            // from the file's start, once no output uses the stream that starts the file.
            args.AddRange(["-map", "0:a:0?", "-c:a", "copy", "-f", "null", "-"]);
        }
        else if (request.ReadFromSeconds is not null)
        {
            // For the same reason. Any of the file's streams can be the one that starts it: a sound the viewer
            // did not choose, often.
            args.AddRange(["-map", "0:v?", "-map", "0:a?", "-c", "copy", "-f", "null", "-"]);
        }

        return args;
    }

    /// <summary>
    /// How far into the file FFmpeg seeks, and how much of what it then reads is thrown away. A viewer's jump goes
    /// straight to its place, and FFmpeg decodes from the keyframe the file's index gives it. Without an index the
    /// request says where to read from. A pass that carries a copy on must not lose a frame at the seam, so it
    /// seeks early and decodes up to its start (see <see cref="CarryOnMarginSeconds"/>).
    /// </summary>
    private static (double Seek, double Discard) Seek(TranscodeRequest request, bool copy, bool carriesOn)
    {
        if (request.StartSeconds <= 0)
        {
            return (0, 0);
        }

        if (carriesOn)
        {
            var margin = Math.Min(CarryOnMarginSeconds, request.StartSeconds);
            return (request.StartSeconds - margin, margin);
        }

        return request.ReadFromSeconds is { } from
            ? (from, request.StartSeconds - from)
            : (request.StartSeconds + (copy ? PastKeyframeSeconds : 0), 0);
    }

    /// <summary>
    /// The input-side options: the device, and hardware decode when the plan uses it. Decode stays on the
    /// device even when the frame has to be filtered in system memory — FFmpeg downloads each decoded
    /// frame — because decoding is the expensive half of a 4K HEVC source.
    /// </summary>
    private static IEnumerable<string> InputOptions(
        EncoderBackend backend, bool devicePipeline, bool hardwareDecode, string vaapiDevicePath)
    {
        var args = new List<string>();
        switch (backend)
        {
            case EncoderBackend.Vaapi:
                // One named device serves the decoder, the filters that upload to it, and the encoder.
                args.AddRange(["-init_hw_device", $"vaapi=va:{vaapiDevicePath}", "-filter_hw_device", "va"]);
                if (hardwareDecode)
                {
                    args.AddRange(["-hwaccel", "vaapi", "-hwaccel_device", "va"]);
                }

                if (devicePipeline)
                {
                    args.AddRange(["-hwaccel_output_format", "vaapi"]);
                }

                break;
            case EncoderBackend.Nvenc when hardwareDecode:
                args.AddRange(["-hwaccel", "cuda"]);
                if (devicePipeline)
                {
                    args.AddRange(["-hwaccel_output_format", "cuda"]);
                }

                break;
            case EncoderBackend.Qsv when hardwareDecode:
                args.AddRange(["-hwaccel", "qsv"]);
                break;
            case EncoderBackend.Amf when hardwareDecode:
                args.AddRange(["-hwaccel", "d3d11va"]);
                break;
        }

        return args;
    }

    private static void AddVideo(
        List<string> args, TranscodeRequest request, EncoderBackend backend, bool copy, bool devicePipeline, int segmentSeconds)
    {
        if (copy)
        {
            args.AddRange(["-map", "0:v:0", "-c:v", "copy"]);
            var filters = CopyFilters(request);
            if (filters.Count > 0)
            {
                args.AddRange(["-bsf:v", string.Join(',', filters)]);
            }

            if (Copies(request, "hevc"))
            {
                args.AddRange(["-tag:v", "hvc1"]);
            }

            return;
        }

        args.AddRange(VideoFilters(request, backend, devicePipeline));

        var codec = request.OutputCodec;
        args.AddRange(["-c:v", EncoderName(backend, codec)]);
        args.AddRange(RateControl(backend, codec, request.Tuning, request.MaxBitrateKbps));
        if (codec == VideoOutputCodec.Hevc)
        {
            // Browsers only play HEVC in MP4 tagged hvc1, not hev1.
            args.AddRange(["-tag:v", "hvc1"]);
        }

        // A keyframe at every segment boundary, so every segment starts cleanly and a seek lands on one.
        args.AddRange(["-force_key_frames", $"expr:gte(t,n_forced*{segmentSeconds.ToString(CultureInfo.InvariantCulture)})"]);
    }

    /// <summary>The video stream's mapping and filters: a plain chain, or a graph when a picture subtitle is burned in.</summary>
    private static string[] VideoFilters(TranscodeRequest request, EncoderBackend backend, bool devicePipeline)
    {
        var chain = devicePipeline ? DeviceChain(request, backend) : SoftwareChain(request, backend);
        if (request.BurnInSubtitleIndex is not { } subtitle)
        {
            return ["-map", "0:v:0", "-vf", chain];
        }

        var (fitted, drawn, place) = SubtitlePlacement(subtitle, request.SourceSize);
        if (request.DolbyVisionDevice is null)
        {
            // The subtitle is drawn over the picture before anything else, at the source's own size, so it
            // scales and tone-maps with the frame it belongs to.
            return ["-filter_complex", $"{fitted}[0:v:0]{drawn}{place},{chain}[v]", "-map", "[v]"];
        }

        // Dolby Vision's colour is read before anything is drawn on the picture: a subtitle drawn into the
        // base layer would be reshaped with it and come out the wrong colour. So the frame is converted at
        // its own size, the subtitle drawn on the SDR picture, and the result scaled.
        var converted = DolbyVisionChain(null, null, EncoderBackend.Software, request.Tuning.ToneMapAlgorithm);
        return
        [
            "-filter_complex",
            $"{fitted}[0:v:0]{converted}[dv];[dv]{drawn}{place},{EncoderChain(request, backend)}[v]",
            "-map", "[v]",
        ];
    }

    /// <summary>
    /// How a picture subtitle is laid on the frame. It is drawn for a canvas of its own, and a disc's is
    /// 1920×1080 whether the film beside it is a 720p encode, a UHD picture or one cut to its scope. Laid on
    /// as it is, it missed the picture or landed in a corner of it, so the whole canvas is fitted into the
    /// frame and centred: nothing that was on it is lost, and the drawing keeps its shape.
    /// </summary>
    private static (string Fitted, string Drawn, string Place) SubtitlePlacement(int streamIndex, (int Width, int Height)? frame)
    {
        var stream = $"[0:{streamIndex.ToString(CultureInfo.InvariantCulture)}]";
        return frame is var (width, height)
            ? (string.Create(CultureInfo.InvariantCulture, $"{stream}scale=w={width}:h={height}:force_original_aspect_ratio=decrease[sub];"),
                "[sub]",
                "overlay=x=(W-w)/2:y=(H-h)/2:eof_action=pass")
            : (string.Empty, stream, "overlay=eof_action=pass");
    }

    /// <summary>Filters for frames that never leave the device: its own scaler, which also converts 10-bit to 8-bit.</summary>
    private static string DeviceChain(TranscodeRequest request, EncoderBackend backend)
    {
        var scale = ScaleOptions(request.MaxWidth, request.MaxHeight);
        return backend == EncoderBackend.Nvenc
            ? $"scale_cuda={(scale is null ? string.Empty : scale + ":")}format=yuv420p"
            : $"scale_vaapi={(scale is null ? string.Empty : scale + ":")}format=nv12";
    }

    /// <summary>
    /// Filters for frames in system memory: cropping away black bars the file carries, then the colour and
    /// the size, then the encoder's pixel format. A cropped picture is scaled to the size it has inside the
    /// frame the box would have made (<see cref="CroppedSize"/>), so the crop only ever takes pixels away.
    /// Dolby Vision is read by libplacebo, which sizes the picture in the same pass, after the colour: the
    /// reshaping is not linear, so it is applied to the decoded samples and not to an average of them, and
    /// a crop before it only chooses which samples. Otherwise scaling comes before tone mapping, because
    /// tone mapping works on 32-bit float planes: on a 4K source brought to 1080p it touches a quarter of
    /// the pixels, which measured twice as fast end to end.
    /// </summary>
    private static string SoftwareChain(TranscodeRequest request, EncoderBackend backend)
    {
        var filters = new List<string>();
        (int Width, int Height)? exactSize = null;
        if (request.Crop is { } crop)
        {
            var picture = crop.Picture;
            filters.Add(string.Create(
                CultureInfo.InvariantCulture, $"crop={picture.Width}:{picture.Height}:{picture.X}:{picture.Y}"));
            exactSize = CroppedSize(crop, request.MaxWidth, request.MaxHeight);
        }

        if (request.DolbyVisionDevice is not null)
        {
            filters.Add(request.Crop is null
                ? DolbyVisionChain(request.MaxWidth, request.MaxHeight, backend, request.Tuning.ToneMapAlgorithm)
                : DolbyVisionChain(exactSize, backend, request.Tuning.ToneMapAlgorithm));
        }
        else
        {
            if (request.Crop is not null)
            {
                if (exactSize is var (width, height))
                {
                    filters.Add(string.Create(CultureInfo.InvariantCulture, $"scale={width}:{height}"));
                }
            }
            else if (ScaleOptions(request.MaxWidth, request.MaxHeight) is { } scale)
            {
                filters.Add($"scale={scale}");
            }

            if (request.ToneMap)
            {
                filters.Add(ToneMapChain(request.Tuning.ToneMapAlgorithm));
            }

            filters.Add($"format={PixelFormat(backend)}");
        }

        if (backend == EncoderBackend.Vaapi)
        {
            filters.Add("hwupload");
        }

        return string.Join(',', filters);
    }

    /// <summary>The filters that hand an SDR frame in system memory to the encoder: its size, its pixel format, and the upload VAAPI needs.</summary>
    private static string EncoderChain(TranscodeRequest request, EncoderBackend backend)
    {
        var filters = new List<string>();
        if (ScaleOptions(request.MaxWidth, request.MaxHeight) is { } scale)
        {
            filters.Add($"scale={scale}");
        }

        filters.Add($"format={PixelFormat(backend)}");
        if (backend == EncoderBackend.Vaapi)
        {
            filters.Add("hwupload");
        }

        return string.Join(',', filters);
    }

    /// <summary>The pixel format an encoder takes from system memory: NV12 for the GPU encoders, planar 4:2:0 for the rest.</summary>
    private static string PixelFormat(EncoderBackend backend) =>
        backend is EncoderBackend.Vaapi or EncoderBackend.Qsv or EncoderBackend.Amf ? "nv12" : "yuv420p";

    /// <summary>
    /// Dolby Vision to SDR BT.709 in one libplacebo pass: the colour is read from the frame's own metadata
    /// (the reshaping and the colour space the RPU carries), brought into SDR with the chosen curve, sized
    /// to fit the box, and written in the encoder's pixel format. Peak detection is off because the RPU
    /// already carries the scene's brightness; the rest are libplacebo's defaults, which cost little on a
    /// GPU. The output is tagged limited-range BT.709 so the encoder and the browser read it as such.
    /// </summary>
    public static string DolbyVisionChain(int? maxWidth, int? maxHeight, EncoderBackend backend, ToneMapAlgorithm algorithm) =>
        DolbyVisionFilter(ScaleOptions(maxWidth, maxHeight), backend, algorithm);

    /// <summary>The same pass at an exact size — a cropped picture's, already fitted — or at its own size when null.</summary>
    public static string DolbyVisionChain((int Width, int Height)? size, EncoderBackend backend, ToneMapAlgorithm algorithm) =>
        DolbyVisionFilter(
            size is var (width, height) ? string.Create(CultureInfo.InvariantCulture, $"w={width}:h={height}") : null,
            backend,
            algorithm);

    private static string DolbyVisionFilter(string? sizeOptions, EncoderBackend backend, ToneMapAlgorithm algorithm)
    {
        var curve = algorithm switch
        {
            ToneMapAlgorithm.Reinhard => "reinhard",
            ToneMapAlgorithm.Mobius => "mobius",
            ToneMapAlgorithm.Bt2390 => "bt.2390",
            _ => "hable",
        };
        var size = sizeOptions is null ? string.Empty : sizeOptions + ":";
        return $"libplacebo={size}format={PixelFormat(backend)}:colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=tv"
            + $":tonemapping={curve}:peak_detect=0:apply_dolbyvision=1";
    }

    /// <summary>The input options that open Vulkan device <paramref name="index"/> of FFmpeg's listing for the filters.</summary>
    private static string[] VulkanDevice(int index) =>
        ["-init_hw_device", $"vulkan={VulkanDeviceName}:{index.ToString(CultureInfo.InvariantCulture)}", "-filter_hw_device", VulkanDeviceName];

    /// <summary><c>ffmpeg -h filter=libplacebo</c>: whether the build's libplacebo filter can apply Dolby Vision metadata at all.</summary>
    public static IReadOnlyList<string> LibplaceboHelp() => ["-hide_banner", "-h", "filter=libplacebo"];

    /// <summary>
    /// Opens Vulkan and starts libplacebo once, at the verbose level that makes FFmpeg list every Vulkan
    /// device and libplacebo name its version. The listing is printed whether or not the rest works.
    /// </summary>
    public static IReadOnlyList<string> VulkanListing() =>
    [
        "-hide_banner", "-nostats", "-loglevel", "verbose", "-nostdin",
        "-init_hw_device", "vulkan=probe", "-filter_hw_device", "probe",
        "-f", "lavfi", "-i", "color=c=gray:s=64x64:r=25:d=0.04",
        "-vf", "libplacebo=format=yuv420p", "-frames:v", "1", "-f", "null", "-",
    ];

    /// <summary>A probe test that converts a few HDR frames with libplacebo on Vulkan device <paramref name="index"/>, as a transcode would.</summary>
    public static IReadOnlyList<string> ColourTest(int index) =>
    [
        "-hide_banner", "-nostats", "-loglevel", "error", "-nostdin", .. VulkanDevice(index),
        "-f", "lavfi", "-i", HdrTestPicture,
        "-vf", DolbyVisionChain(160, 120, EncoderBackend.Software, ToneMapAlgorithm.Hable),
        "-frames:v", "3", "-f", "null", "-",
    ];

    /// <summary>
    /// A probe test of the VAAPI shape of the conversion: libplacebo opening the GPU by itself while the
    /// filters' device is VAAPI's, and the frame uploaded to and encoded by VAAPI.
    /// </summary>
    public static IReadOnlyList<string> ColourVaapiTest(string vaapiDevicePath) =>
    [
        "-hide_banner", "-nostats", "-loglevel", "error", "-nostdin",
        "-init_hw_device", $"vaapi=va:{vaapiDevicePath}", "-filter_hw_device", "va",
        "-f", "lavfi", "-i", HdrTestPicture,
        "-vf", DolbyVisionChain(160, 120, EncoderBackend.Vaapi, ToneMapAlgorithm.Hable) + ",hwupload",
        "-c:v", EncoderName(EncoderBackend.Vaapi, VideoOutputCodec.H264), "-frames:v", "3", "-f", "null", "-",
    ];

    /// <summary>
    /// HDR (PQ or HLG) to SDR BT.709: linearise, bring the highlights down with the chosen curve, and
    /// re-encode to BT.709. Done in software, which is why it takes the frame off the device.
    /// </summary>
    public static string ToneMapChain(ToneMapAlgorithm algorithm)
    {
        var curve = algorithm switch
        {
            ToneMapAlgorithm.Reinhard => "reinhard",
            ToneMapAlgorithm.Mobius => "mobius",
            ToneMapAlgorithm.Bt2390 => "bt2390",
            _ => "hable",
        };
        return "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,"
            + $"tonemap=tonemap={curve}:desat=0,zscale=t=bt709:m=bt709:r=tv";
    }

    /// <summary>
    /// The options that shrink the picture to fit a box and never enlarge it: each side is the smaller of
    /// the source's and the box's, the aspect ratio is kept by shrinking into that, and the result stays
    /// even as H.264 needs. Null when nothing caps the size. The same options serve every scaler FFmpeg
    /// has (<c>scale</c>, <c>scale_vaapi</c>, <c>scale_cuda</c>).
    /// </summary>
    public static string? ScaleOptions(int? maxWidth, int? maxHeight)
    {
        if (maxWidth is null && maxHeight is null)
        {
            return null;
        }

        var width = maxWidth is { } w ? $"'min(iw,{w.ToString(CultureInfo.InvariantCulture)})'" : "iw";
        var height = maxHeight is { } h ? $"'min(ih,{h.ToString(CultureInfo.InvariantCulture)})'" : "ih";
        return $"w={width}:h={height}:force_original_aspect_ratio=decrease:force_divisible_by=2";
    }

    /// <summary>
    /// Quality and speed in each encoder's own terms: a constant-quality target when nothing caps the
    /// bitrate, a capped variable rate when something does. Every value is an integer or a word from a
    /// closed switch.
    /// </summary>
    public static IReadOnlyList<string> RateControl(
        EncoderBackend backend, VideoOutputCodec codec, EncodeTuning tuning, int? maxBitrateKbps)
    {
        var quality = Math.Clamp(tuning.Quality, 15, 40).ToString(CultureInfo.InvariantCulture);
        var capped = maxBitrateKbps is > 0;
        var rate = capped ? maxBitrateKbps!.Value.ToString(CultureInfo.InvariantCulture) + "k" : string.Empty;
        var buffer = capped ? (maxBitrateKbps!.Value * 2).ToString(CultureInfo.InvariantCulture) + "k" : string.Empty;
        var args = new List<string>();

        switch (backend)
        {
            case EncoderBackend.Nvenc:
                args.AddRange(["-preset", tuning.Preset switch
                {
                    EncoderPreset.Fastest => "p1",
                    EncoderPreset.Fast => "p3",
                    EncoderPreset.Balanced => "p4",
                    _ => "p6",
                }]);
                args.AddRange(["-rc", "vbr", "-cq", quality]);
                args.AddRange(capped ? ["-b:v", rate, "-maxrate", rate, "-bufsize", buffer] : ["-b:v", "0"]);
                break;
            case EncoderBackend.Qsv:
                args.AddRange(["-preset", tuning.Preset switch
                {
                    EncoderPreset.Fastest => "veryfast",
                    EncoderPreset.Fast => "faster",
                    EncoderPreset.Balanced => "medium",
                    _ => "slower",
                }]);
                args.AddRange(capped ? ["-b:v", rate, "-maxrate", rate, "-bufsize", buffer] : ["-global_quality", quality]);
                break;
            case EncoderBackend.Vaapi:
                args.AddRange(capped
                    ? ["-rc_mode", "VBR", "-b:v", rate, "-maxrate", rate, "-bufsize", buffer]
                    : ["-rc_mode", "CQP", "-qp", quality]);
                break;
            case EncoderBackend.Amf:
                args.AddRange(["-quality", tuning.Preset switch
                {
                    EncoderPreset.Fastest or EncoderPreset.Fast => "speed",
                    EncoderPreset.Balanced => "balanced",
                    _ => "quality",
                }]);
                args.AddRange(capped
                    ? ["-rc", "vbr_peak", "-b:v", rate, "-maxrate", rate, "-bufsize", buffer]
                    : ["-rc", "cqp", "-qp_i", quality, "-qp_p", quality]);
                break;
            default:
                args.AddRange(["-preset", tuning.Preset switch
                {
                    EncoderPreset.Fastest => "ultrafast",
                    EncoderPreset.Fast => "veryfast",
                    EncoderPreset.Balanced => "fast",
                    _ => "medium",
                }]);
                args.AddRange(["-crf", quality]);
                if (capped)
                {
                    args.AddRange(["-maxrate", rate, "-bufsize", buffer]);
                }

                if (tuning.Threads > 0)
                {
                    args.AddRange(["-threads", tuning.Threads.ToString(CultureInfo.InvariantCulture)]);
                }

                if (codec == VideoOutputCodec.Hevc)
                {
                    args.AddRange(["-x265-params", "log-level=error"]);
                }

                break;
        }

        return args;
    }

    /// <summary>
    /// The layouts AAC has a number for. For any other one, 5.1 with side speakers included, which is how
    /// AC-3 and DTS films decode, the encoder describes the speakers in the stream itself, and a browser refuses to
    /// play that at all: no sound and no picture. FFmpeg picks the nearest one of these, which for side
    /// speakers only renames them.
    /// </summary>
    internal const string AacLayoutFilter = "aformat=channel_layouts=mono|stereo|3.0|4.0|5.0|5.1|7.1";

    private static void AddAudio(List<string> args, TranscodeRequest request)
    {
        if (request.AudioStreamIndex is { } audioIndex)
        {
            args.AddRange(["-map", "0:" + audioIndex.ToString(CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-c:a", request.AudioCodec]);
        if (request.AudioCodec == "copy")
        {
            return;
        }

        args.AddRange(["-b:a", Math.Clamp(request.Tuning.AudioBitrateKbps, 64, 640).ToString(CultureInfo.InvariantCulture) + "k"]);
        if (request.AudioChannels is { } channels and > 0)
        {
            args.AddRange(["-ac", channels.ToString(CultureInfo.InvariantCulture)]);
        }

        if (request.AudioCodec == "aac")
        {
            args.AddRange(["-af", AacLayoutFilter]);
        }
    }

    private static void AddHls(List<string> args, TranscodeRequest request, int segmentSeconds)
    {
        args.AddRange(["-f", "hls", "-hls_time", segmentSeconds.ToString(CultureInfo.InvariantCulture), "-hls_playlist_type", "event"]);
        if (request.SegmentStartNumber > 0)
        {
            args.AddRange(["-start_number", request.SegmentStartNumber.ToString(CultureInfo.InvariantCulture)]);
        }

        if (request.Fmp4Segments)
        {
            args.AddRange([
                "-hls_segment_type", "fmp4",
                "-hls_fmp4_init_filename", InitSegmentName,
                "-hls_segment_filename", Path.Combine(request.OutputDirectory, "seg_%03d.m4s"),
            ]);
        }
        else
        {
            args.AddRange(["-hls_segment_filename", Path.Combine(request.OutputDirectory, "seg_%03d.ts")]);
        }

        args.Add(Path.Combine(request.OutputDirectory, ManifestName));
    }

    /// <summary>
    /// A probe test that encodes a few frames of a generated picture on <paramref name="backend"/> and
    /// throws them away — proof the encoder, its driver and the device all work, which a listed encoder
    /// name is not.
    /// </summary>
    public static IReadOnlyList<string> EncodeTest(EncoderBackend backend, VideoOutputCodec codec, string vaapiDevicePath)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error" };
        if (backend == EncoderBackend.Vaapi)
        {
            args.AddRange(["-vaapi_device", vaapiDevicePath]);
        }

        args.AddRange(["-nostdin", "-f", "lavfi", "-i", "color=c=black:s=320x240:r=25:d=0.4"]);
        args.AddRange(["-vf", backend switch
        {
            EncoderBackend.Vaapi => "format=nv12,hwupload",
            EncoderBackend.Qsv or EncoderBackend.Amf => "format=nv12",
            _ => "format=yuv420p",
        }]);
        args.AddRange(["-c:v", EncoderName(backend, codec), "-frames:v", "5", "-f", "null", "-"]);
        return args;
    }

    /// <summary>
    /// A probe test that decodes <paramref name="samplePath"/> on the device and keeps the frame there
    /// through the device's own filter, so a silent fall back to software decode fails the test instead of
    /// passing it. Null for a backend with no such pipeline here.
    /// </summary>
    public static IReadOnlyList<string>? DecodeTest(
        EncoderBackend backend, VideoOutputCodec encodeWith, string samplePath, string vaapiDevicePath)
    {
        string[] input;
        string filter;
        switch (backend)
        {
            case EncoderBackend.Vaapi:
                input = ["-hwaccel", "vaapi", "-hwaccel_device", vaapiDevicePath, "-hwaccel_output_format", "vaapi"];
                filter = "scale_vaapi=format=nv12";
                break;
            case EncoderBackend.Nvenc:
                input = ["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"];
                filter = "scale_cuda=format=yuv420p";
                break;
            case EncoderBackend.Qsv:
                input = ["-hwaccel", "qsv", "-hwaccel_output_format", "qsv"];
                filter = "vpp_qsv=format=nv12";
                break;
            case EncoderBackend.Amf:
                input = ["-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"];
                filter = "hwdownload,format=nv12";
                break;
            default:
                return null;
        }

        return
        [
            "-hide_banner", "-nostats", "-loglevel", "error", .. input, "-nostdin", "-i", samplePath,
            "-vf", filter, "-c:v", EncoderName(backend, encodeWith), "-frames:v", "5", "-f", "null", "-",
        ];
    }

    /// <summary>A few frames of a generated picture encoded in software — the clip a decode test decodes.</summary>
    public static IReadOnlyList<string> Sample(VideoOutputCodec codec, string samplePath) =>
    [
        "-hide_banner", "-nostats", "-loglevel", "error", "-nostdin", "-y",
        "-f", "lavfi", "-i", "testsrc2=s=320x240:r=25:d=0.4",
        "-c:v", codec == VideoOutputCodec.Hevc ? "libx265" : "libx264",
        .. codec == VideoOutputCodec.Hevc ? ["-x265-params", "log-level=error"] : Array.Empty<string>(),
        "-pix_fmt", "yuv420p", samplePath,
    ];
}
