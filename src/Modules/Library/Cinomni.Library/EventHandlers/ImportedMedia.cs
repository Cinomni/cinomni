using Cinomni.Import.Contracts;
using Cinomni.Library.Contracts;

namespace Cinomni.Library.EventHandlers;

/// <summary>Import's wire shapes in Library's own vocabulary, for every event that describes a file.</summary>
internal static class ImportedMedia
{
    public static List<MediaStreamInput> Streams(MediaInfo mediaInfo) =>
        mediaInfo.Streams
            .Select(s => new MediaStreamInput(
                s.Index,
                KindOf(s.Kind),
                s.Codec,
                s.Language,
                s.Channels,
                s.Width,
                s.Height,
                BitDepth: null,        // ffprobe bit-depth extraction is a later enrichment
                RangeOf(s.VideoRange),
                s.IsDefault,
                s.IsForced))
            .ToList();

    /// <summary>A failed probe reports zeros: "unknown", not a zero-length file.</summary>
    public static double? Duration(MediaInfo mediaInfo) => mediaInfo.DurationSeconds > 0 ? mediaInfo.DurationSeconds : null;

    public static long? Bitrate(MediaInfo mediaInfo) => mediaInfo.Bitrate > 0 ? mediaInfo.Bitrate : null;

    /// <summary>The stated quality, or null when the name said nothing.</summary>
    public static ReleaseQuality? Quality(ReleaseQualityInfo? quality) =>
        quality is null ? null : new ReleaseQuality(quality.Source, quality.Resolution, quality.Modifier, quality.Revision);

    public static MediaFileOrigin Origin(LibraryFileOrigin origin) =>
        origin == LibraryFileOrigin.Imported ? MediaFileOrigin.Imported : MediaFileOrigin.Adopted;

    /// <summary>
    /// A range Import named, or null. Only an exact member name counts: <c>Enum.TryParse</c> alone would
    /// also take "99" or "2,4" from the wire and store a value the enumeration does not have.
    /// </summary>
    private static VideoRangeType? RangeOf(string? name) =>
        name is not null
        && Enum.GetNames<VideoRangeType>().Contains(name, StringComparer.Ordinal)
        && Enum.TryParse<VideoRangeType>(name, ignoreCase: false, out var range)
            ? range
            : null;

    private static MediaStreamType KindOf(MediaStreamKind kind) => kind switch
    {
        MediaStreamKind.Video => MediaStreamType.Video,
        MediaStreamKind.Audio => MediaStreamType.Audio,
        _ => MediaStreamType.Subtitle,
    };
}
