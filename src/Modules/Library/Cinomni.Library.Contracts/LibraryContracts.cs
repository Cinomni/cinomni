using Cinomni.Kernel.Identifiers;

namespace Cinomni.Library.Contracts;

/// <summary>Stable internal identity of a media asset (UUIDv7). Minted by Import, owned by Library.</summary>
public readonly record struct MediaAssetId(Guid Value)
{
    public static MediaAssetId New() => new(Uuid7.New());

    public override string ToString() => Value.ToString();
}

/// <summary>Stable internal identity of a media version (UUIDv7).</summary>
public readonly record struct MediaVersionId(Guid Value)
{
    public static MediaVersionId New() => new(Uuid7.New());

    public override string ToString() => Value.ToString();
}

/// <summary>
/// The lifecycle of a media asset. It becomes <see cref="Active"/> when a download is imported
/// (⇠ MediaAvailable) or a file already on the disk is adopted (⇠ LibraryFileAdopted), goes
/// <see cref="Missing"/> while a scan finds its file gone (the record and everybody's progress stay, and
/// it is active again when the file returns), <see cref="Upgraded"/> when a better version replaces it,
/// and <see cref="Removed"/> once its title leaves the catalogue or its folder is forgotten.
/// </summary>
public enum MediaAssetState
{
    Active = 1,
    Upgraded = 2,
    Missing = 3,
    Removed = 4,
}

/// <summary>
/// Whose file a version is. <see cref="Adopted"/> files were on the disk before Cinomni knew them: they
/// are played and never moved, renamed, written beside or deleted. Persisted as text.
/// </summary>
public enum MediaFileOrigin
{
    Imported = 1,
    Adopted = 2,
}

/// <summary>The kind of an elementary media stream (stored relationally, not as JSON).</summary>
public enum MediaStreamType
{
    Video = 1,
    Audio = 2,
    Subtitle = 3,
}

/// <summary>The dynamic-range classification of a video stream (nullable for non-video / unknown).</summary>
public enum VideoRangeType
{
    Sdr = 1,
    Hdr10 = 2,
    Hdr10Plus = 3,
    DoVi = 4,
    Hlg = 5,
}

/// <summary>Projection of one relational media stream.</summary>
public sealed record MediaStreamSummary(
    int StreamIndex,
    MediaStreamType Type,
    string? Codec,
    string? Language,
    int? Channels,
    int? Width,
    int? Height,
    int? BitDepth,
    VideoRangeType? VideoRangeType,
    bool IsDefault,
    bool IsForced,
    bool IsExternal);

/// <summary>
/// Whether a subtitle stream is text. A text subtitle (SubRip, ASS, WebVTT, MP4 timed text) is shown by a
/// browser once converted to WebVTT; a picture one (PGS, VobSub, DVB) only by burning it into the video,
/// which turns direct play into a full re-encode. A sidecar is always text: only Subtitles adds one, and it
/// writes SubRip, ASS or WebVTT.
/// </summary>
public static class SubtitleStreams
{
    private static readonly HashSet<string> TextCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text",
    };

    public static bool IsText(MediaStreamSummary stream) =>
        stream.Type == MediaStreamType.Subtitle
        && (stream.IsExternal || (stream.Codec is { } codec && TextCodecs.Contains(codec)));
}

/// <summary>
/// One stored file path with the asset and version carrying it. Deliberately the whole of what a
/// path-repair pass needs and nothing else: it enumerates the library, so anything richer would
/// materialise every asset's streams to move a file.
/// </summary>
/// <param name="Origin">Whose file it is: a pass that moves files leaves an adopted one alone.</param>
public sealed record MediaVersionPath(
    Guid AssetId,
    Guid VersionId,
    string FullPath,
    MediaFileOrigin Origin = MediaFileOrigin.Imported);

/// <summary>The quality of the file an asset was registered with, and the units it serves.</summary>
/// <param name="Quality">Null when it is not known, as for what a unit holds now.</param>
public sealed record RegisteredQuality(Guid AssetId, IReadOnlyList<Guid> UnitIds, ReleaseQuality? Quality);

/// <summary>What the library has for a catalog unit it has, or once had, a file for.</summary>
/// <param name="IsPlayed">Something in the library plays it.</param>
/// <param name="IsExpected">Nothing plays it, and the library waits for the file that did, which is missing.</param>
public sealed record UnitHolding(Guid UnitId, bool IsPlayed, bool IsExpected);

/// <summary>
/// What the library holds about one file on the disk, for the scanner that compares the two.
/// </summary>
/// <param name="FullPath">The path of the version: the live one when the asset has one, or the last it had.</param>
/// <param name="FileRevision">The last event about this asset's file that the library applied.</param>
/// <param name="IsCurrent">
/// Whether the asset plays from this file, or did last. False for a file it played before another one
/// took its place.
/// </param>
public sealed record TrackedMediaFile(
    Guid AssetId,
    Guid WorkId,
    MediaAssetState State,
    string FullPath,
    MediaFileOrigin Origin,
    IReadOnlyList<Guid> UnitIds,
    int FileRevision,
    bool IsCurrent = true);

/// <summary>
/// Projection of one media version (an edition/stack of a file) and its streams.
/// <see cref="DurationSeconds"/> and <see cref="Bitrate"/> (bits per second) are what the probe
/// measured, null when it could not say; trailing optional so existing construction sites are unaffected.
/// <see cref="Origin"/> says whether the file is somebody's own, and <see cref="Edition"/> names the cut.
/// A <see cref="Retired"/> version is one the asset had before: another file has taken its place.
/// </summary>
public sealed record MediaVersionSummary(
    MediaVersionId Id,
    string RelativePath,
    string FullPath,
    long Size,
    string? ReleaseGroup,
    IReadOnlyList<MediaStreamSummary> Streams,
    double? DurationSeconds = null,
    long? Bitrate = null,
    MediaFileOrigin Origin = MediaFileOrigin.Imported,
    string? Edition = null,
    bool Retired = false);

/// <summary>
/// Projection of a media asset's current state. <see cref="UnitIds"/> is trailing optional so
/// existing construction sites are unaffected; it is what tells two episode assets of one series
/// apart, which <see cref="WorkId"/> alone cannot.
/// </summary>
public sealed record MediaAssetSummary(
    MediaAssetId Id,
    Guid WorkId,
    MediaAssetState State,
    MediaVersionId? PrimaryVersionId,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Guid>? UnitIds = null);

/// <summary>
/// The full view of an asset: its state, its versions (with streams), the monitored targets that
/// acquired it and the catalog units it serves. The two id lists are distinct id spaces that happen
/// to coincide for a movie; <see cref="UnitIds"/> is trailing optional.
/// </summary>
public sealed record MediaAssetDetail(
    MediaAssetSummary Asset,
    IReadOnlyList<MediaVersionSummary> Versions,
    IReadOnlyList<Guid> TargetIds,
    IReadOnlyList<Guid>? UnitIds = null);
