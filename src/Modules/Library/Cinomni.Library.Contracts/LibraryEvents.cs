using Cinomni.Kernel.Messaging;

namespace Cinomni.Library.Contracts;

/// <summary>Stable registered names of the Library integration events.</summary>
public static class LibraryEventNames
{
    public const string MediaAssetRegistered = "library.media-asset-registered";
    public const string MediaAssetAvailabilityChanged = "library.media-asset-availability-changed";
    public const string MediaAssetOvertaken = "library.media-asset-overtaken";
}

/// <summary>
/// A media asset was registered in the library with its version and relational streams. Consumed by
/// Subtitles (start a subtitle search), Playback (cache), and Notifications. Carries a stream summary
/// count so a consumer can act without reloading. Ids travel as raw <see cref="Guid"/> for wire
/// stability. Keyed by the asset.
/// </summary>
/// <param name="UnitIds">
/// The catalog units the asset serves — the work id for a movie, one or more episode ids for a
/// series file. Without them a season pack reads as "Series X is available" N times with nothing
/// distinguishing the episodes, and every consumer would have to reach back into Library to find out
/// which episode it just got. Trailing optional: the payload is persisted as jsonb, so an in-flight
/// 1.x row deserializes with it null.
/// </param>
/// <param name="Adopted">
/// The file belongs to somebody else's folder. Subtitles reads it to leave the folder alone: nothing is
/// searched for and nothing is written beside it. Trailing optional: a row written before this existed
/// is an import.
/// </param>
public sealed record MediaAssetRegistered(
    Guid AssetId,
    Guid WorkId,
    Guid VersionId,
    int StreamCount,
    IReadOnlyList<Guid>? UnitIds = null,
    bool Adopted = false) : DomainEvent
{
    public override string IdempotencyKey => $"media-asset-registered:{AssetId}";
}

/// <summary>
/// The library heard of an imported file after the one that landed later and replaces it, so it was put on
/// record as replaced and never played. Raised instead of <see cref="MediaAssetRegistered"/>: nothing is to be
/// fetched for the file or announced about it. Consumed by Import, which sets it aside. Keyed by the asset.
/// </summary>
/// <param name="AssetId">The asset that landed first.</param>
/// <param name="OvertakenBy">The asset that landed later and has its place.</param>
public sealed record MediaAssetOvertaken(Guid AssetId, Guid WorkId, Guid OvertakenBy) : DomainEvent
{
    public override string IdempotencyKey => $"media-asset-overtaken:{AssetId}";
}

/// <summary>
/// What the library can play of a work changed otherwise than by a file arriving for it: a file went missing
/// or came back, a folder was forgotten, or a file that served several units was replaced by one that does
/// not serve them all. Catalog counts again from it.
/// </summary>
/// <param name="UnitIds">
/// The units this change is about: those nothing else serves when <paramref name="Available"/> is false,
/// and those the asset serves when it is true. The work id for a film, episode ids for a series.
/// </param>
/// <param name="Revision">The state of the asset's file this follows from; part of the key, because it happens repeatedly.</param>
/// <param name="ReplacedBy">
/// The asset that took this one's place, when that is the reason. Being replaced is not a report about the
/// file, so it has no revision of its own: without this it would have the key of the report before it, and a
/// file that is missing when it is replaced has already used that one. Trailing optional: an event written
/// before this existed has it null.
/// </param>
public sealed record MediaAssetAvailabilityChanged(
    Guid AssetId,
    Guid WorkId,
    IReadOnlyList<Guid> UnitIds,
    bool Available,
    int Revision,
    Guid? ReplacedBy = null) : DomainEvent
{
    public override string IdempotencyKey => ReplacedBy is { } successor
        ? $"media-asset-availability:{AssetId}:{Revision}:{successor}"
        : $"media-asset-availability:{AssetId}:{Revision}";
}
