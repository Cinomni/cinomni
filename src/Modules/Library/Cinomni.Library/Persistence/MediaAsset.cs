using Cinomni.Library.Contracts;

namespace Cinomni.Library.Persistence;

/// <summary>
/// The Library aggregate root: the registered <b>media asset</b> — a file with its versions and
/// relational streams — tied to a catalog work and the monitored targets it serves. Its identity
/// is minted by Import (the asset id carried in <c>MediaAvailable</c> and <c>LibraryFileAdopted</c>) but
/// Library owns the rows. An asset has one live version at a time; the ones it had before stay as history.
/// </summary>
public sealed class MediaAsset
{
    public Guid Id { get; init; }

    /// <summary>The catalog work this asset belongs to (inter-schema reference, no physical FK).</summary>
    public Guid WorkId { get; init; }

    public MediaAssetState State { get; private set; }

    /// <summary>The version chosen for playback (set when the primary version is added).</summary>
    public Guid? PrimaryVersionId { get; private set; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// When the import that brought the asset landed its file. Null for an adopted one, and for one registered
    /// before this was recorded.
    /// </summary>
    public DateTimeOffset? LandedAt { get; init; }

    /// <summary>Optimistic-concurrency counter (bumped on each state change).</summary>
    public int Version { get; private set; }

    /// <summary>
    /// The last thing a scan reported about this asset's file. A report that is not newer has already
    /// been applied, or was overtaken by one that has.
    /// </summary>
    public int FileRevision { get; private set; }

    public List<MediaVersion> Versions { get; } = [];

    public List<AssetTargetLink> TargetLinks { get; } = [];

    /// <summary>The catalog units this asset serves — one for a movie, N for a multi-episode file.</summary>
    public List<AssetUnitLink> UnitLinks { get; } = [];

    /// <summary>Creates an asset in <see cref="MediaAssetState.Active"/> from an import (⇠ MediaAvailable).</summary>
    public static MediaAsset Create(Guid assetId, Guid workId, DateTimeOffset now, DateTimeOffset? landedAt = null) => new()
    {
        Id = assetId,
        WorkId = workId,
        State = MediaAssetState.Active,
        CreatedAt = now,
        LandedAt = landedAt?.ToUniversalTime(),
        Version = 0,
    };

    /// <summary>
    /// Whether this asset has the place of a file that landed at <paramref name="fullPath"/> at
    /// <paramref name="landedAt"/> and that the library hears of only now: it landed later. One that is missing
    /// its file gives way, since it plays nothing, unless it landed on that very path: then the other file is not
    /// there any more. Without both times there is no telling. Needs <see cref="Versions"/> loaded.
    /// </summary>
    public bool HasOvertaken(string fullPath, DateTimeOffset? landedAt) =>
        LandedAt > landedAt && (State == MediaAssetState.Active || CurrentVersion?.FullPath == fullPath);

    /// <summary>Adds a version; the first one added becomes the primary (playable) version.</summary>
    public void AddVersion(MediaVersion version)
    {
        Versions.Add(version);
        PrimaryVersionId ??= version.Id;
    }

    /// <summary>
    /// The version the asset plays, or played last. Needs <see cref="Versions"/> loaded.
    /// </summary>
    public MediaVersion? CurrentVersion =>
        Versions.FirstOrDefault(v => v.Id == PrimaryVersionId) ?? Versions.FirstOrDefault(v => v.RetiredAt is null);

    /// <summary>
    /// Whether a report about the file is news. Anything else is a redelivery, or arrived after a later one.
    /// </summary>
    public bool AcceptFileRevision(int revision)
    {
        if (revision <= FileRevision)
        {
            return false;
        }

        FileRevision = revision;
        Version++;
        return true;
    }

    /// <summary>
    /// Plays <paramref name="version"/> from now on, whatever state the asset was in: the file is there.
    /// The version it had before is retired rather than changed, because what was read out of a file
    /// (its streams, its picture area) belongs to that file.
    /// </summary>
    public void PlayFrom(MediaVersion version, DateTimeOffset now)
    {
        foreach (var previous in Versions)
        {
            previous.Retire(now);
        }

        Versions.Add(version);
        PrimaryVersionId = version.Id;
        State = MediaAssetState.Active;
        Version++;
    }

    /// <summary>The very file the asset had is back: it is playable again with nothing to read twice.</summary>
    public void Restore(MediaVersion version)
    {
        version.Revive();
        PrimaryVersionId = version.Id;
        State = MediaAssetState.Active;
        Version++;
    }

    /// <summary>
    /// The file is gone from the disk. The version stays live: it is what the asset plays again if the
    /// file returns.
    /// </summary>
    public bool MarkMissing()
    {
        if (State != MediaAssetState.Active)
        {
            return false;
        }

        State = MediaAssetState.Missing;
        Version++;
        return true;
    }

    /// <summary>
    /// Retires this asset because a better release replaced it. Only a live asset (active, or missing its
    /// file) can be upgraded away, so a redelivered registration finds it already retired and changes nothing.
    /// <para>
    /// It stays in the library as a row: the file it points at is in the recycle folder rather than
    /// deleted, and a household that wants the old copy back needs the record of what it was. Its
    /// versions are retired with it (needs <see cref="Versions"/> loaded): the replacement lands on the
    /// path they name, and only live versions have to name a path no other live version does.
    /// </para>
    /// </summary>
    public bool MarkUpgraded(DateTimeOffset now)
    {
        if (State is not (MediaAssetState.Active or MediaAssetState.Missing))
        {
            return false;
        }

        State = MediaAssetState.Upgraded;
        foreach (var version in Versions)
        {
            version.Retire(now);
        }

        Version++;
        return true;
    }

    /// <summary>
    /// The work this asset served was removed from the catalog: a live asset (active, or missing its file)
    /// becomes <see cref="MediaAssetState.Removed"/> and its versions are retired, so nothing offers it for
    /// playback again. An asset already upgraded away, or already removed, is left as it is.
    /// </summary>
    /// <returns>True when the asset changed; false for a redelivery or an asset that was not live.</returns>
    public bool MarkRemoved(DateTimeOffset now)
    {
        if (State is not (MediaAssetState.Active or MediaAssetState.Missing))
        {
            return false;
        }

        State = MediaAssetState.Removed;
        foreach (var version in Versions)
        {
            version.Retire(now);
        }

        Version++;
        return true;
    }

    /// <summary>Links the asset to a monitored target it serves (idempotent per target).</summary>
    public void LinkTarget(Guid targetId)
    {
        if (targetId == Guid.Empty || TargetLinks.Any(l => l.TargetId == targetId))
        {
            return;
        }

        TargetLinks.Add(new AssetTargetLink { AssetId = Id, TargetId = targetId });
    }

    /// <summary>
    /// Links the asset to a catalog unit it serves (idempotent per unit, empty ids skipped). Returns
    /// the link when one was added, or null when it was already there — the caller needs to know,
    /// because only genuinely new links have to be inserted.
    /// </summary>
    public AssetUnitLink? LinkUnit(Guid unitId)
    {
        if (unitId == Guid.Empty || UnitLinks.Any(l => l.UnitId == unitId))
        {
            return null;
        }

        var link = new AssetUnitLink { AssetId = Id, UnitId = unitId };
        UnitLinks.Add(link);
        return link;
    }
}
