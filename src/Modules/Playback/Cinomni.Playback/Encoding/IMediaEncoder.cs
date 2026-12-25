using Cinomni.Playback.Contracts;

namespace Cinomni.Playback.Encoding;

/// <summary>
/// What to transcode/remux to HLS: the input file, the output directory, the target codecs (or copy),
/// which encoder backend to prefer for an actual video encode, whether that backend should also
/// decode the source in hardware, and the selected tracks. Codec names are validated against a
/// closed whitelist by the adapter; <see cref="Backend"/> and <see cref="AccelerateDecode"/> only
/// ever come from the process's own <c>HardwareCapabilitiesCache</c> by way of the playback plan,
/// never from a caller-supplied value, so the adapter can pick its FFmpeg codec name and hwaccel argv
/// from a closed switch over the enum rather than trusting a value.
/// <para>
/// The ceilings (<see cref="MaxWidth"/>, <see cref="MaxHeight"/>, <see cref="MaxBitrateKbps"/>) come
/// from the plan — the client's screen or a rung of the server's own quality ladder — and only apply to
/// an actual encode; <see cref="StartSeconds"/> starts the output that far into the file.
/// </para>
/// <para>
/// The rest is also the plan's: whether HDR is brought to SDR (<see cref="ToneMap"/>), and for Dolby
/// Vision on which Vulkan device (<see cref="DolbyVisionDevice"/>), which picture
/// subtitle is burned in, how many audio channels are kept, whether the segments are fragmented MP4
/// (HEVC in a browser needs it), the picture to crop black bars away to, and the operator's encoder
/// tuning at the time the session opened.
/// </para>
/// </summary>
public sealed record TranscodeRequest(
    string InputPath,
    string OutputDirectory,
    string VideoCodec,
    string AudioCodec,
    EncoderBackend Backend,
    bool AccelerateDecode,
    int? AudioStreamIndex,
    int? SubtitleStreamIndex,
    int? MaxWidth = null,
    int? MaxHeight = null,
    int? MaxBitrateKbps = null,
    double StartSeconds = 0)
{
    /// <summary>
    /// Where in the file reading begins, earlier than <see cref="StartSeconds"/>, for a file with no index of its
    /// keyframes; what lies between the two is read and thrown away. Null leaves it to FFmpeg, which finds the
    /// keyframe it needs in the file's index.
    /// </summary>
    public double? ReadFromSeconds { get; init; }

    /// <summary>
    /// How far into the stream the viewer's place is, in seconds: zero for a conversion, which starts there, and
    /// up to the distance between two keyframes for a copied picture. The stream is handed over once it reaches
    /// past it, so what follows the place is there when the player gets to it.
    /// </summary>
    public double ViewerAtSeconds { get; init; }

    public bool ToneMap { get; init; }

    /// <summary>
    /// The index, in FFmpeg's own Vulkan listing, of the device that reads a Dolby Vision source's colour
    /// from its metadata and brings it to SDR (libplacebo); null for no such conversion. It takes the place
    /// of the HDR10 curve <see cref="ToneMap"/> otherwise asks for. A VAAPI encode keeps the filters'
    /// device for its own upload, so there libplacebo opens the GPU by itself and the index serves the
    /// software retry.
    /// </summary>
    public int? DolbyVisionDevice { get; init; }

    /// <summary>The absolute index of a picture subtitle stream to burn into the video; null for none.</summary>
    public int? BurnInSubtitleIndex { get; init; }

    /// <summary>
    /// The size of the source's frame, which a burned-in subtitle is fitted to: it is drawn for a canvas of
    /// its own, often another size. Null when it is not known, and the subtitle is laid on as it is.
    /// </summary>
    public (int Width, int Height)? SourceSize { get; init; }

    /// <summary>The channel count to fold the audio down to; null keeps the source's.</summary>
    public int? AudioChannels { get; init; }

    public bool Fmp4Segments { get; init; }

    /// <summary>
    /// What a copied video is, since each codec needs something of its own in the stream; null when it is
    /// converted or not known. Compared with the names it knows, never put in an argument.
    /// </summary>
    public string? CopiedVideo { get; init; }

    /// <summary>
    /// The picture inside black bars the file carries, to crop the frame to before anything else, and the
    /// frame it is scaled from; null keeps the frame whole. Its edges are on even pixels (see
    /// <see cref="FfmpegCommand.EvenCrop"/>), and a crop keeps the frame in system memory, where FFmpeg's
    /// <c>crop</c> filter works.
    /// </summary>
    public FrameCrop? Crop { get; init; }

    public EncodeTuning Tuning { get; init; } = EncodeTuning.Default;

    /// <summary>
    /// Video only: no audio is mapped. A prepared copy converts its picture in pieces and takes its sound
    /// from the source in one pass at the end, so a pass that was interrupted leaves no seam in the sound.
    /// </summary>
    public bool VideoOnly { get; init; }

    /// <summary>The number the first segment is given, so a pass that carries on never reuses a finished segment's name.</summary>
    public int SegmentStartNumber { get; init; }

    /// <summary>
    /// Added to every output timestamp. A prepared copy gives every pass the same base plus where the
    /// pass starts, so no pass begins below zero and the pieces join without a jump.
    /// </summary>
    public double TimestampOffsetSeconds { get; init; }

    /// <summary>
    /// Runs FFmpeg at the lowest CPU priority, and first in line if the system runs out of memory: work
    /// nobody is watching yet must never take the CPU or the memory from a stream somebody is.
    /// </summary>
    public bool Background { get; init; }

    /// <summary>The codec an encode produces — read off the whitelisted software codec name.</summary>
    public VideoOutputCodec OutputCodec => VideoCodec == "libx265" ? VideoOutputCodec.Hevc : VideoOutputCodec.H264;
}

/// <summary>The operator's encoder tuning, captured when the session opened (see <see cref="TranscodingOptions"/>).</summary>
public sealed record EncodeTuning(
    EncoderPreset Preset,
    int Quality,
    int Threads,
    ToneMapAlgorithm ToneMapAlgorithm,
    int AudioBitrateKbps)
{
    public static EncodeTuning Default { get; } = From(TranscodingOptions.Default);

    public static EncodeTuning From(TranscodingOptions options) =>
        new(options.Preset, options.Quality, options.Threads, options.ToneMapAlgorithm, options.AudioBitrateKbps);
}

/// <summary>
/// The result of starting a transcode: where the HLS manifest lives, which backend actually ran it,
/// and the process that is still producing it. <see cref="BackendUsed"/> differs from the request's
/// <see cref="TranscodeRequest.Backend"/> exactly when the planned hardware backend failed and the
/// adapter fell back to software (a bounded, one-time retry) — the caller persists that fact rather
/// than silently accepting a plan that no longer describes what happened.
/// <para>
/// <see cref="Process"/> belongs to the caller from this point on: nothing else will ever stop it.
/// </para>
/// </summary>
public sealed record TranscodeOutput(string ManifestPath, EncoderBackend BackendUsed, IRunningTranscode Process);

/// <summary>
/// A transcode the encoder started and handed over. It runs until it finishes the file on its own or
/// is disposed; disposing kills it (and anything it spawned) and is safe to repeat.
/// </summary>
public interface IRunningTranscode : IAsyncDisposable
{
    /// <summary>Whether the process is gone, on its own or because it was disposed.</summary>
    bool HasExited { get; }

    /// <summary>
    /// The operating system's id for the process, and when it started — recorded on the job so that a
    /// later run can stop this process, and only this one, if the host dies without stopping it. Null
    /// when the operating system would not say.
    /// </summary>
    int? ProcessId { get; }

    DateTimeOffset? StartedAt { get; }

    /// <summary>The exit code once the process is gone and the code could be read; otherwise null.</summary>
    int? ExitCode { get; }

    /// <summary>
    /// The last lines the process wrote to stderr, bounded. It can quote the media path, so it belongs
    /// on the transcode job row and nowhere else — never in a log line, a response, an event or a metric.
    /// </summary>
    string Diagnostics { get; }
}

/// <summary>
/// Port to FFmpeg for HLS delivery. The production adapter
/// (<see cref="FfmpegMediaEncoder"/>) spawns FFmpeg as an isolated process with an <b>argv</b> list
/// (never a shell), so its failure never takes down the server and no value can inject a flag. Tests
/// substitute a fake. Not run by the module's unit tests (FFmpeg is a deployment concern, like the
/// ffprobe binary and the libtorrent sidecar); the planner is tested without it.
/// <para>
/// A start either hands back a manifest and the running process, or throws — an FFmpeg that exits
/// without ever writing a manifest is a failed start, not a session with nothing to serve. Whatever
/// the outcome, no process is left running that the caller was not handed.
/// </para>
/// </summary>
public interface IMediaEncoder
{
    Task<TranscodeOutput> StartHlsAsync(TranscodeRequest request, CancellationToken cancellationToken = default);
}
