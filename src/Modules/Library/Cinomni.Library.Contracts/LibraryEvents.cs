using Cinomni.Kernel.Messaging;

namespace Cinomni.Library.Contracts;

/// <summary>Stable registered names of the Library integration events.</summary>
public static class LibraryEventNames
{
    public const string MediaAssetRegistered = "library.media-asset-registered";
    public const string MediaAssetAvailabilityChanged = "library.media-asset-availability-changed";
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
/// What the library can play of a work changed without anything having been imported: a file went missing
/// or came back, or a folder was forgotten. Catalog counts again from it.
/// </summary>
/// <param name="UnitIds">
/// The units this change is about: those nothing else serves when <paramref name="Available"/> is false,
/// and those the asset serves when it is true. The work id for a film, episode ids for a series.
/// </param>
/// <param name="Revision">The state of the asset's file this follows from; part of the key, because it happens repeatedly.</param>
public sealed record MediaAssetAvailabilityChanged(
    Guid AssetId,
    Guid WorkId,
    IReadOnlyList<Guid> UnitIds,
    bool Available,
    int Revision) : DomainEvent
{
    public override string IdempotencyKey => $"media-asset-availability:{AssetId}:{Revision}";
}
