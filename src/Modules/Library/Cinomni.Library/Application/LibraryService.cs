using Cinomni.Library.Contracts;
using Cinomni.Library.Persistence;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Library.Application;

/// <summary>
/// Registers media assets from the import pipeline. The asset, its primary version, its relational
/// streams and its target links are written together with the <c>MediaAssetRegistered</c> event in
/// one unit of work. Idempotent by the asset id (minted by Import), so the at-least-once
/// delivery of <c>MediaAvailable</c> cannot duplicate an asset.
/// </summary>
public sealed class LibraryService(
    LibraryDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus) : ILibraryCommands
{
    public async Task RegisterMediaAssetAsync(RegisterMediaAssetRequest request, CancellationToken cancellationToken = default)
    {
        // Idempotent per asset — but NOT a bare early return. A redelivery may legitimately carry a
        // link the stored asset does not hold yet (the second episode of a multi-episode file), and
        // dropping it silently is unrecoverable without a manual correction.
        var existing = await dbContext.Assets
            .Include(a => a.TargetLinks)
            .Include(a => a.UnitLinks)
            .FirstOrDefaultAsync(a => a.Id == request.AssetId, cancellationToken);
        if (existing is not null)
        {
            await AddMissingLinksAsync(existing, request.TargetIds, request.UnitIds ?? [], cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var quality = QualityOf(request.Streams, request.Quality);
        var relativePath = Path.GetFileName(request.FullPath);
        var version = MediaVersion.Create(
            request.AssetId, relativePath, request.FullPath, request.Size, quality, releaseGroup: null, request.Streams,
            request.DurationSeconds, request.Bitrate);

        var asset = MediaAsset.Create(request.AssetId, request.WorkId, now, request.LandedAt);
        asset.AddVersion(version);
        foreach (var targetId in request.TargetIds)
        {
            asset.LinkTarget(targetId);
        }

        foreach (var unitId in request.UnitIds ?? [])
        {
            asset.LinkUnit(unitId);
        }

        var unitIds = asset.UnitLinks.Select(l => l.UnitId).ToList();
        var superseded = await SupersededAssetsAsync(request.WorkId, unitIds, request.FullPath, cancellationToken);
        if (superseded.Where(other => other.HasOvertaken(request.FullPath, request.LandedAt)).MaxBy(other => other.LandedAt) is { } later)
        {
            await RegisterOvertakenAsync(asset, later.Id, now, cancellationToken);
            return;
        }

        var lost = await UnitsLeftWithoutAFileAsync(superseded, unitIds, cancellationToken);

        await unitOfWork.ExecuteAsync(async token =>
        {
            // In the same transaction as the arrival: an episode served by two active assets is one the
            // library would offer twice, and the older file is in the recycle folder by now or goes there
            // next, so the second offer plays nothing. Saved first, on its own: the replacement usually takes the
            // very path the version it replaces names, and only a retired version stops holding that
            // path — an insert ordered ahead of the retirement would collide with it.
            foreach (var previous in superseded)
            {
                previous.MarkUpgraded(now);
            }

            await dbContext.SaveChangesAsync(token);

            dbContext.Assets.Add(asset); // new root → cascade inserts versions, streams and links
            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(
                new MediaAssetRegistered(
                    asset.Id, asset.WorkId, version.Id, version.Streams.Count,
                    UnitIds: unitIds.Count == 0 ? null : unitIds),
                token);
            await PublishLostAsync(lost, asset.Id, token);
        }, cancellationToken);
    }

    /// <summary>
    /// Puts an asset on record that was replaced before the library heard of it, the way it would be had the two
    /// arrived in the order they landed in: retired, and with what only it holds counted as gone. It retires
    /// nothing itself, since it takes nobody's place.
    /// </summary>
    private Task RegisterOvertakenAsync(
        MediaAsset asset, Guid overtakenBy, DateTimeOffset now, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(async token =>
        {
            asset.MarkUpgraded(now);
            dbContext.Assets.Add(asset);
            await dbContext.SaveChangesAsync(token);

            await eventBus.PublishAsync(new MediaAssetOvertaken(asset.Id, asset.WorkId, overtakenBy), token);
            // Whoever counts what is available has heard of the file from Import as well, and believes all of it plays.
            await PublishLostAsync(await UnitsLeftWithoutAFileAsync([asset], [], token), overtakenBy, token);
        }, cancellationToken);

    /// <summary>
    /// Says which units a replaced asset served and nothing plays any more: the other episode of a file with
    /// two, when a better one arrives for the first. In the transaction that retires it, or the catalogue
    /// would go on offering an episode that cannot be played.
    /// </summary>
    private async Task PublishLostAsync(
        IReadOnlyList<(MediaAsset Asset, IReadOnlyList<Guid> Units)> lost, Guid replacedBy, CancellationToken cancellationToken)
    {
        foreach (var (previous, units) in lost)
        {
            await eventBus.PublishAsync(
                new MediaAssetAvailabilityChanged(
                    previous.Id, previous.WorkId, units, Available: false, previous.FileRevision, replacedBy),
                cancellationToken);
        }
    }

    /// <summary>
    /// The active assets this arrival replaces: those serving any of the same catalog units, and the one
    /// of the same work whose live file sits at the very path the arrival does. Scoped to the work, since
    /// a unit id is a catalog id and means nothing outside it.
    /// <para>
    /// The path matters for assets registered before unit links existed: they serve no unit on record,
    /// and without it an upgrade landing on their path could never register. An arrival with neither
    /// replaces nothing — retiring by work id alone would take a whole series' episodes out with one file.
    /// </para>
    /// </summary>
    private async Task<List<MediaAsset>> SupersededAssetsAsync(
        Guid workId,
        IReadOnlyList<Guid> unitIds,
        string fullPath,
        CancellationToken cancellationToken)
    {
        return await dbContext.Assets
            .Include(a => a.Versions)
            .Where(a => a.WorkId == workId
                && (a.State == MediaAssetState.Active || a.State == MediaAssetState.Missing)
                && (a.UnitLinks.Any(l => unitIds.Contains(l.UnitId))
                    || a.Versions.Any(v => v.RetiredAt == null && v.FullPath == fullPath)))
            .ToListAsync(cancellationToken);
    }

    public async Task AttachMediaFileAsync(AttachMediaFileRequest request, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var asset = await dbContext.Assets
            .Include(a => a.Versions).ThenInclude(v => v.Streams)
            .Include(a => a.UnitLinks)
            .FirstOrDefaultAsync(a => a.Id == request.AssetId, cancellationToken);
        var isNew = asset is null;
        asset ??= MediaAsset.Create(request.AssetId, request.WorkId, now);
        if (!asset.AcceptFileRevision(request.Revision))
        {
            return;
        }

        var wasPlayable = !isNew && asset.State == MediaAssetState.Active;
        var isBack = asset.State is MediaAssetState.Removed || isNew;
        var newLinks = request.UnitIds.Select(asset.LinkUnit).OfType<AssetUnitLink>().ToList();
        var unitIds = asset.UnitLinks.Select(l => l.UnitId).ToList();

        // The very file it had before: its streams, and everything derived from them, still hold.
        var same = asset.Versions
            .OrderByDescending(v => v.Id == asset.PrimaryVersionId)
            .FirstOrDefault(v => IsSameFile(v, request));
        var version = same is null ? NewVersion(request) : null;
        if (version is not null && asset.CurrentVersion is { } before && before.FullPath == version.FullPath)
        {
            KeepExternalSubtitles(before, version);
        }

        var superseded = (await SupersededAssetsAsync(request.WorkId, unitIds, request.FullPath, cancellationToken))
            .Where(a => a.Id != asset.Id)
            .ToList();
        var lost = await UnitsLeftWithoutAFileAsync(superseded, unitIds, cancellationToken);

        await unitOfWork.ExecuteAsync(async token =>
        {
            foreach (var previous in superseded)
            {
                previous.MarkUpgraded(now);
            }

            if (!isNew)
            {
                // New children of a tracked aggregate (client-assigned keys) → add to their sets explicitly.
                dbContext.UnitLinks.AddRange(newLinks);
                foreach (var previous in asset.Versions.Where(v => v != same))
                {
                    previous.Retire(now);
                }
            }

            // On its own first, as a registration does: a retired version has to let go of its path before
            // another row may name it.
            await dbContext.SaveChangesAsync(token);

            if (version is not null)
            {
                asset.PlayFrom(version, now);
            }
            else
            {
                asset.Restore(same!);
            }

            if (isNew)
            {
                dbContext.Assets.Add(asset);
            }
            else if (version is not null)
            {
                dbContext.Versions.Add(version);
            }

            await dbContext.SaveChangesAsync(token);

            var current = version ?? same!;
            if (isBack)
            {
                await eventBus.PublishAsync(
                    new MediaAssetRegistered(
                        asset.Id, asset.WorkId, current.Id, current.Streams.Count, unitIds,
                        Adopted: request.Origin == MediaFileOrigin.Adopted),
                    token);
            }

            if (!wasPlayable && !isNew)
            {
                await eventBus.PublishAsync(
                    new MediaAssetAvailabilityChanged(asset.Id, asset.WorkId, unitIds, Available: true, request.Revision),
                    token);
            }

            await PublishLostAsync(lost, asset.Id, token);
        }, cancellationToken);
    }

    public Task MarkFileMissingAsync(Guid assetId, int revision, CancellationToken cancellationToken = default) =>
        TakeAwayAsync(assetId, revision, static (asset, _) => asset.MarkMissing(), cancellationToken);

    public Task ForgetFileAsync(Guid assetId, int revision, CancellationToken cancellationToken = default) =>
        TakeAwayAsync(assetId, revision, static (asset, now) => asset.MarkRemoved(now), cancellationToken);

    /// <summary>
    /// The asset can no longer be played. Catalog is told only about the units nothing else serves, and only
    /// when something changed. Forgetting a file that was already gone is a change: nobody expects it back.
    /// </summary>
    private async Task TakeAwayAsync(
        Guid assetId,
        int revision,
        Func<MediaAsset, DateTimeOffset, bool> change,
        CancellationToken cancellationToken)
    {
        var asset = await dbContext.Assets
            .Include(a => a.Versions)
            .Include(a => a.UnitLinks)
            .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken);
        if (asset is null || !asset.AcceptFileRevision(revision))
        {
            return;
        }

        var lost = change(asset, DateTimeOffset.UtcNow) ? await UnitsLeftWithoutAFileAsync([asset], [], cancellationToken) : [];

        await unitOfWork.ExecuteAsync(async token =>
        {
            await dbContext.SaveChangesAsync(token);
            foreach (var (_, units) in lost)
            {
                await eventBus.PublishAsync(
                    new MediaAssetAvailabilityChanged(asset.Id, asset.WorkId, units, Available: false, revision),
                    token);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// The units each leaving asset served that neither <paramref name="arriving"/> nor any other active
    /// asset serves. An asset that takes nothing away is left out.
    /// </summary>
    private async Task<List<(MediaAsset Asset, IReadOnlyList<Guid> Units)>> UnitsLeftWithoutAFileAsync(
        IReadOnlyList<MediaAsset> leaving,
        IReadOnlyList<Guid> arriving,
        CancellationToken cancellationToken)
    {
        if (leaving.Count == 0)
        {
            return [];
        }

        var leavingIds = leaving.Select(a => a.Id).ToList();
        var links = await dbContext.UnitLinks
            .AsNoTracking()
            .Where(l => leavingIds.Contains(l.AssetId))
            .ToListAsync(cancellationToken);
        var units = links.Select(l => l.UnitId).Distinct().ToList();
        var served = await dbContext.Assets
            .AsNoTracking()
            .Where(a => a.State == MediaAssetState.Active && !leavingIds.Contains(a.Id))
            .SelectMany(a => a.UnitLinks)
            .Where(l => units.Contains(l.UnitId))
            .Select(l => l.UnitId)
            .ToListAsync(cancellationToken);
        var covered = served.Concat(arriving).ToHashSet();

        var lost = new List<(MediaAsset, IReadOnlyList<Guid>)>();
        foreach (var asset in leaving)
        {
            var own = links.Where(l => l.AssetId == asset.Id).Select(l => l.UnitId).Where(covered.Add).ToList();
            if (own.Count > 0)
            {
                lost.Add((asset, own));
            }
        }

        return lost;
    }

    private static bool IsSameFile(MediaVersion version, AttachMediaFileRequest request) =>
        version.FullPath == request.FullPath
        && version.Size == request.Size
        && version.Origin == request.Origin
        && version.Streams
            .Where(s => !s.IsExternal)
            .OrderBy(s => s.StreamIndex)
            .Select(s => (s.StreamIndex, s.Type, s.Codec, s.Language, s.Width, s.Height, s.Channels))
            .SequenceEqual(request.Streams
                .OrderBy(s => s.StreamIndex)
                .Select(s => (s.StreamIndex, s.Type, s.Codec, s.Language, s.Width, s.Height, s.Channels)));

    /// <summary>
    /// A file changed where it is still has the same subtitle files beside it. They are announced once,
    /// when the asset is registered, so nothing would add them to the new version again.
    /// </summary>
    private static void KeepExternalSubtitles(MediaVersion before, MediaVersion version)
    {
        var next = version.Streams.Count == 0 ? 0 : version.Streams.Max(s => s.StreamIndex) + 1;
        foreach (var stream in before.Streams
            .Where(s => s.IsExternal && s.Type == MediaStreamType.Subtitle && s.Language is not null)
            .OrderBy(s => s.StreamIndex))
        {
            version.Streams.Add(MediaStream.ExternalSubtitle(version.Id, next++, stream.Language!, stream.IsForced));
        }
    }

    private static MediaVersion NewVersion(AttachMediaFileRequest request) =>
        MediaVersion.Create(
            request.AssetId,
            Path.GetFileName(request.FullPath),
            request.FullPath,
            request.Size,
            QualityOf(request.Streams, request.Quality),
            releaseGroup: null,
            request.Streams,
            request.DurationSeconds,
            request.Bitrate,
            request.Origin,
            request.Edition);

    public async Task RelocateAssetFileAsync(
        Guid assetId,
        string fromPath,
        string toPath,
        int revision = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(toPath))
        {
            return;
        }

        // Matched on the old path: the asset may carry more than one version, and only the one that
        // named the moved file is the one that moved. A redelivery finds nothing to match — the row
        // already says toPath — and writes nothing, which is what makes the command safe to repeat.
        var asset = await dbContext.Assets.Include(a => a.Versions).FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken);
        var versions = asset?.Versions.Where(v => v.FullPath == fromPath).ToList() ?? [];
        var isNews = asset?.AcceptFileRevision(revision) == true;
        if (versions.Count == 0 && !isNews)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(async token =>
        {
            foreach (var version in versions)
            {
                version.Relocate(toPath);
            }

            await dbContext.SaveChangesAsync(token);
        }, cancellationToken);
    }

    public async Task LinkAssetUnitsAsync(
        Guid assetId,
        IReadOnlyList<Guid> unitIds,
        CancellationToken cancellationToken = default)
    {
        if (unitIds.Count == 0)
        {
            return;
        }

        var asset = await dbContext.Assets
            .Include(a => a.UnitLinks)
            .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken);
        if (asset is null)
        {
            return; // unknown asset — nothing to link
        }

        await AddMissingLinksAsync(asset, [], unitIds, cancellationToken);
    }

    /// <summary>Adds only the links the asset does not already hold; writes nothing when there are none.</summary>
    private async Task AddMissingLinksAsync(
        MediaAsset asset,
        IReadOnlyList<Guid> targetIds,
        IReadOnlyList<Guid> unitIds,
        CancellationToken cancellationToken)
    {
        var addedTargets = new List<AssetTargetLink>();
        foreach (var targetId in targetIds)
        {
            var before = asset.TargetLinks.Count;
            asset.LinkTarget(targetId);
            if (asset.TargetLinks.Count > before)
            {
                addedTargets.Add(asset.TargetLinks[^1]);
            }
        }

        var addedUnits = unitIds.Select(asset.LinkUnit).OfType<AssetUnitLink>().ToList();
        if (addedTargets.Count == 0 && addedUnits.Count == 0)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(async token =>
        {
            // New children of a tracked aggregate (client-assigned keys) → add to their sets explicitly.
            dbContext.TargetLinks.AddRange(addedTargets);
            dbContext.UnitLinks.AddRange(addedUnits);
            await dbContext.SaveChangesAsync(token);
        }, cancellationToken);
    }

    public async Task AddExternalSubtitleAsync(Guid assetId, string language, bool forced, CancellationToken cancellationToken = default)
    {
        var asset = await dbContext.Assets
            .Include(a => a.Versions).ThenInclude(v => v.Streams)
            .FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id == asset.PrimaryVersionId) ?? asset?.Versions.FirstOrDefault();
        if (version is null)
        {
            return; // unknown asset or no version to attach to
        }

        // Idempotent: one external subtitle track per language.
        if (version.Streams.Any(s => s.Type == MediaStreamType.Subtitle && s.IsExternal
            && string.Equals(s.Language, language, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var nextIndex = version.Streams.Count == 0 ? 0 : version.Streams.Max(s => s.StreamIndex) + 1;
        var stream = MediaStream.ExternalSubtitle(version.Id, nextIndex, language, forced);
        version.Streams.Add(stream);

        await unitOfWork.ExecuteAsync(async token =>
        {
            // New child of a tracked aggregate (client-assigned key) → add to its set explicitly.
            dbContext.Streams.Add(stream);
            await dbContext.SaveChangesAsync(token);
        }, cancellationToken);
    }

    /// <summary>
    /// The version's quality, from both things that know part of it: the file's own geometry, which is
    /// the truthful resolution, and the release name, which is the only witness to the source.
    /// <para>
    /// Geometry wins on resolution — a release labelled 1080p that is really 720p is a lie the pixels
    /// settle. The source has no such arbiter, so it is taken as stated or left unknown.
    /// </para>
    /// </summary>
    private static MediaQuality QualityOf(IReadOnlyList<MediaStreamInput> streams, ReleaseQuality? stated)
    {
        var measured = MeasuredQuality(streams);
        if (stated is not { } release)
        {
            return measured;
        }

        return measured with
        {
            Source = release.Source,
            Modifier = release.Modifier,
            Revision = release.Revision,
            // Only when the file itself could not be measured: an unprobed file (an empty stream list
            // after a failed probe) still registers, and then the name is all there is.
            Resolution = measured.Resolution ?? release.Resolution,
        };
    }

    private static MediaQuality MeasuredQuality(IReadOnlyList<MediaStreamInput> streams)
    {
        foreach (var stream in streams)
        {
            if (stream.Type == MediaStreamType.Video && stream.Height is > 0)
            {
                return MediaQuality.FromPicture(stream.Width, stream.Height);
            }
        }

        return MediaQuality.Unknown;
    }
}
