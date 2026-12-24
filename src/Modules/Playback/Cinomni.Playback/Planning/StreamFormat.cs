namespace Cinomni.Playback.Planning;

/// <summary>
/// What the stream a file is repackaged into can carry. A client says which codecs it plays, and that is
/// about files: the same codec inside a stream segment is another matter. MPEG-TS, the usual segment,
/// takes H.264 with AAC or MP3 (and Dolby, for a client that plays it); HEVC, AV1 and VP9 are only played
/// from fragmented MP4; VP8 from neither. Anything else plays without its picture or without its sound,
/// and neither FFmpeg nor the player reports it.
/// </summary>
public static class StreamFormat
{
    /// <summary>The video codecs that can be copied into a stream, as a plan states them.</summary>
    public const string VideoCodecs = "h264,hevc,av1,vp9";

    /// <summary>Whether a copy of this codec has to be sent as fragmented MP4.</summary>
    public static bool NeedsFragmentedMp4(string? videoCodec) => Is(videoCodec, "hevc") || Is(videoCodec, "av1") || Is(videoCodec, "vp9");

    /// <summary>A file with no known video codec is left to FFmpeg, as it always was.</summary>
    public static bool CanCopyVideo(string? videoCodec) =>
        videoCodec is null || Is(videoCodec, "h264") || NeedsFragmentedMp4(videoCodec);

    /// <summary>Whether the sound can go into the stream beside <paramref name="videoCodec"/> without being converted.</summary>
    public static bool CanCopyAudio(string audioCodec, string? videoCodec) =>
        Is(audioCodec, "aac") || Is(audioCodec, "ac3") || Is(audioCodec, "eac3")
        || (Is(audioCodec, "mp3") && !NeedsFragmentedMp4(videoCodec));

    private static bool Is(string? codec, string name) => string.Equals(codec, name, StringComparison.OrdinalIgnoreCase);
}
