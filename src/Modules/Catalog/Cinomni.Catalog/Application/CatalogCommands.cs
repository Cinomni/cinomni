using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cinomni.Catalog.Application;

public sealed class CatalogCommands(
    CatalogDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    SeriesStructureService seriesStructure,
    CollectionPlacementService placement,
    ILogger<CatalogCommands> logger)
    : ICatalogCommands
{
    // Match the mapped Work column widths (CatalogDbContext) so an ACL copy never overflows the write.
    private const int TitleMaxLength = 500;
    private const int LanguageMaxLength = 20;

    /// <summary>Same cap as the snapshot's own overview column, so nothing the provider sent is cut twice.</summary>
    internal const int OverviewMaxLength = 8000;

    /// <summary>A work has a handful of genres; a provider answering with hundreds is not describing it.</summary>
    private const int MaxGenres = 32;

    public async Task<Result> RemoveWorkAsync(WorkId workId, bool deleteFiles, CancellationToken cancellationToken = default)
    {
        var found = false;

        // Read under the row lock enrichment also takes (LockWorkAsync): an id a snapshot gave the work a
        // moment ago is then among the ones removal strips, rather than left behind on a removed work.
        await unitOfWork.ExecuteAsync(async token =>
        {
            var work = await LockWorkAsync(workId.Value, token);
            found = work is not null;
            if (work is null)
            {
                return;
            }

            work.Remove(DateTimeOffset.UtcNow);

            // A list the work came from would otherwise add it straight back on its next run: the entry is
            // kept, marked, and the list refresh leaves a removed title alone.
            var entries = await dbContext.ImportListEntries
                .Where(e => e.WorkId == work.Id)
                .ToListAsync(token);
            foreach (var entry in entries)
            {
                entry.Outcome = TrendingListRefresh.Removed;
            }

            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(new WorkRemoved(work.Id, work.Kind.ToString(), work.Title, deleteFiles), token);
        }, cancellationToken);

        return found
            ? Result.Success()
            : Result.Failure(new Error("catalog.work_not_found", "No work with this id is in the catalog."));
    }

    public Task<Result<WorkId>> AddMovieAsync(
        string title,
        int? year,
        IReadOnlyList<ExternalId> externalIds,
        CollectionId? collection = null,
        bool monitored = true,
        CancellationToken cancellationToken = default) =>
        AddWorkAsync(WorkKind.Movie, WorkStatus.Released, title, year, externalIds, collection, monitored, cancellationToken);

    public Task<Result<WorkId>> AddSeriesAsync(
        string title,
        int? year,
        IReadOnlyList<ExternalId> externalIds,
        CollectionId? collection = null,
        bool monitored = true,
        CancellationToken cancellationToken = default) =>
        // A newly added series is presumed to still be airing until a provider snapshot says otherwise;
        // AttachMetadataSnapshot narrows it to Ended (or Announced) from the snapshot's series status.
        AddWorkAsync(WorkKind.Series, WorkStatus.Continuing, title, year, externalIds, collection, monitored, cancellationToken);

    /// <summary>
    /// The one identity path both kinds of work take. Extracted so the rule-16 external-id dedupe exists
    /// exactly once, and so a series publishes the very same single <see cref="WorkAdded"/> a movie does —
    /// consumers need no new subscription and the "one outbox message per add" guarantee is unchanged.
    /// </summary>
    private async Task<Result<WorkId>> AddWorkAsync(
        WorkKind kind,
        WorkStatus initialStatus,
        string title,
        int? year,
        IReadOnlyList<ExternalId> externalIds,
        CollectionId? collection,
        bool monitored,
        CancellationToken cancellationToken)
    {
        var normalizedTitle = title.Trim();
        if (normalizedTitle.Length == 0)
        {
            return Result<WorkId>.Failure(new Error("catalog.invalid_title", "Title must not be empty."));
        }

        // Never mint a new identity for a work we already know by external id.
        if (await FindByExternalIdsAsync(kind, externalIds, cancellationToken) is { } known)
        {
            return Result<WorkId>.Success(known);
        }

        var work = new Work
        {
            Id = Uuid7.New(),
            Kind = kind,
            CollectionId = await DefaultCollectionIdAsync(cancellationToken),
            Title = normalizedTitle,
            SortTitle = SortTitles.Normalize(normalizedTitle),
            Year = year,
            Status = initialStatus,
            AddedAt = DateTimeOffset.UtcNow,
        };

        // A work always sits somewhere. A collection named on the add is an operator's choice and pins
        // the work there; otherwise the rules place it — by kind, title and year only for now, and held
        // from members until enrichment brings genres and a rating and places it again. Every add path
        // that passes external ids also asks Metadata for them, which is what ends the hold.
        if (collection is { } named)
        {
            work.PinTo(named.Value);
        }
        else
        {
            await placement.PlaceNewAsync(work, expectsMetadata: externalIds.Count > 0, cancellationToken);
        }

        foreach (var externalId in externalIds)
        {
            work.ExternalIdentifiers.Add(new ExternalIdentifier
            {
                Id = Uuid7.New(),
                WorkId = work.Id,
                Provider = externalId.Provider,
                Value = externalId.Value,
                Kind = kind,
            });
        }

        try
        {
            // The work and its WorkAdded event commit together.
            await unitOfWork.ExecuteAsync(async token =>
            {
                dbContext.Works.Add(work);
                await dbContext.SaveChangesAsync(token);
                await eventBus.PublishAsync(new WorkAdded(work.Id, work.Kind.ToString(), work.Title, work.Year, monitored), token);
            }, cancellationToken);
        }
        catch (DbUpdateException failure) when (IsDuplicateIdentity(failure) && dbContext.Database.CurrentTransaction is null)
        {
            // Someone else added the title between the look and the write. It is there now, which is what was
            // asked for. Inside a caller's transaction nothing more can be read, so there the failure is the caller's.
            if (await FindByExternalIdsAsync(kind, externalIds, cancellationToken) is not { } winner)
            {
                throw;
            }

            return Result<WorkId>.Success(winner);
        }

        return Result<WorkId>.Success(new WorkId(work.Id));
    }

    /// <summary>
    /// The work that already goes by one of these ids — of this kind: a provider can number films and shows
    /// independently, so the same id can name one of each.
    /// </summary>
    private async Task<WorkId?> FindByExternalIdsAsync(
        WorkKind kind, IReadOnlyList<ExternalId> externalIds, CancellationToken cancellationToken)
    {
        foreach (var externalId in externalIds)
        {
            var existing = await dbContext.ExternalIdentifiers
                .Where(e => e.Provider == externalId.Provider && e.Value == externalId.Value && e.Kind == kind)
                .Select(e => (Guid?)e.WorkId)
                .FirstOrDefaultAsync(cancellationToken);

            if (existing is { } workId)
            {
                return new WorkId(workId);
            }
        }

        return null;
    }

    private static bool IsDuplicateIdentity(DbUpdateException failure) =>
        failure.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    /// <inheritdoc />
    public Task SyncSeriesStructureAsync(
        Guid workId,
        SeriesStructure structure,
        CancellationToken cancellationToken = default) =>
        // The upsert is a file of its own: it is the largest single behaviour in the module and the one
        // that must never delete a row (see SeriesStructureService).
        seriesStructure.SyncAsync(workId, structure, cancellationToken);

    /// <summary>
    /// The default collection's id. Seeded by the migration and by <c>MigrateCatalogAsync</c>, so it is
    /// always there; the constant is the fallback for a context that somehow has none.
    /// </summary>
    private async Task<Guid> DefaultCollectionIdAsync(CancellationToken cancellationToken)
    {
        var id = await dbContext.Collections
            .Where(c => c.IsDefault)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return id ?? DefaultCollection.Id;
    }

    public async Task MarkWorkAvailableAsync(Guid workId, Guid targetId, CancellationToken cancellationToken = default)
    {
        var work = await dbContext.Works.FirstOrDefaultAsync(w => w.Id == workId, cancellationToken);

        // Unknown work (inter-schema ref, no FK) or already available — nothing to do. Setting the
        // flag is idempotent, and we only announce the first transition to available.
        if (work is null || work.HasAsset)
        {
            return;
        }

        work.HasAsset = true;
        work.MissingFileCount = 0;
        await unitOfWork.ExecuteAsync(async token =>
        {
            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(new WorkAvailable(workId, targetId), token);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task MarkEpisodeAvailableAsync(
        Guid episodeId,
        Guid assetId,
        Guid targetId,
        CancellationToken cancellationToken = default)
    {
        var episode = await dbContext.Episodes.FirstOrDefaultAsync(e => e.Id == episodeId, cancellationToken);

        // Unknown episode (a stale unit id on a redelivered import) or already available. The second case
        // is the season-pack fan-out being redelivered at-least-once: every episode must count once.
        if (episode is null || !episode.MarkAvailable())
        {
            return;
        }

        var work = await dbContext.Works.FirstOrDefaultAsync(w => w.Id == episode.WorkId, cancellationToken);
        var wasAvailable = work is null || work.HasAsset;

        await unitOfWork.ExecuteAsync(async token =>
        {
            await dbContext.SaveChangesAsync(token);

            if (work is not null)
            {
                await RecountAsync(work, token);
                await dbContext.SaveChangesAsync(token);
            }

            await eventBus.PublishAsync(
                new EpisodeAvailable(
                    episode.WorkId,
                    episode.SeasonId,
                    episode.Id,
                    episode.SeasonNumber,
                    episode.Number,
                    assetId,
                    targetId),
                token);

            // Movie-era consumers (Monitoring, Notifications) only know the work-level transition, so the
            // work's FIRST available episode announces it exactly once — as a movie import would.
            if (!wasAvailable)
            {
                await eventBus.PublishAsync(new WorkAvailable(episode.WorkId, targetId), token);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task MarkUnitsUnavailableAsync(
        Guid workId,
        IReadOnlyList<Guid> unitIds,
        IReadOnlySet<Guid> missingFiles,
        CancellationToken cancellationToken = default)
    {
        var work = await dbContext.Works.FirstOrDefaultAsync(w => w.Id == workId, cancellationToken);
        if (work is null || unitIds.Count == 0)
        {
            return;
        }

        var episodes = await dbContext.Episodes
            .Where(e => e.WorkId == workId && unitIds.Contains(e.Id))
            .ToListAsync(cancellationToken);

        await unitOfWork.ExecuteAsync(async token =>
        {
            foreach (var episode in episodes)
            {
                episode.MarkUnavailable(missingFiles.Contains(episode.Id));
            }

            if (episodes.Count > 0)
            {
                await dbContext.SaveChangesAsync(token);
                await RecountAsync(work, token);
            }
            else if (unitIds.Contains(workId))
            {
                work.HasAsset = false;
                work.MissingFileCount = missingFiles.Contains(workId) ? 1 : 0;
            }

            await dbContext.SaveChangesAsync(token);
        }, cancellationToken);
    }

    /// <summary>
    /// Counts a series' episodes from the rows, inside the transaction that changed them, instead of adding and
    /// taking away: the rollups can then never drift, however many commands land for one import.
    /// </summary>
    private async Task RecountAsync(Work work, CancellationToken cancellationToken)
    {
        var episodes = dbContext.Episodes.Where(e => e.WorkId == work.Id);
        work.AvailableEpisodeCount = await episodes.CountAsync(e => e.HasAsset, cancellationToken);
        work.MissingFileCount = await episodes.CountAsync(e => e.FileMissing, cancellationToken);
        work.HasAsset = work.AvailableEpisodeCount > 0;
    }

    public async Task AttachMetadataSnapshotAsync(
        Guid workId,
        Guid snapshotId,
        string title,
        string? originalLanguage,
        int? year,
        int? runtimeMinutes,
        string? posterUrl,
        string? backdropUrl,
        WorkStatus? status = null,
        IReadOnlyList<string>? genres = null,
        string? contentRating = null,
        string? overview = null,
        IReadOnlyList<ExternalId>? externalIds = null,
        CancellationToken cancellationToken = default)
    {
        // Re-clamp at the ACL: a snapshot field can be wider than the Work column (title up to 1000,
        // language up to 200), so truncate to the column widths or a hostile/garbage value overflows the
        // write. Poster/backdrop share the snapshot's 1000-char cap, so they need no re-clamp.
        var normalizedTitle = Text.Truncate(title.Trim(), TitleMaxLength)!;
        if (normalizedTitle.Length == 0)
        {
            return; // never blank the title from a bad snapshot
        }

        // Everything happens under the work's row lock, taken before the work is read: removal takes the
        // same lock (RemoveWorkAsync), so a snapshot can never give ids to a work whose removal committed
        // after this read — the removed work would then be what the next add of the title finds.
        // Enrichment is what brings the facts most rules read (genres arrive after the work does), so the
        // work is re-placed in the same unit of work: it is never visible on its old shelf under new
        // metadata, and a pin taken meanwhile is not overwritten.
        // Enrichment is a Catalog-internal write; no integration event (nothing downstream depends on it yet).
        await unitOfWork.ExecuteAsync(async token =>
        {
            var work = await LockWorkAsync(workId, token);

            // Unknown or removed work (inter-schema ref, no FK; the query filter hides a removed one), or
            // this snapshot already applied — nothing to do.
            if (work is null || work.MetadataSnapshotId == snapshotId)
            {
                return;
            }

            work.ApplyMetadata(
                normalizedTitle, SortTitles.Normalize(normalizedTitle), Text.Truncate(originalLanguage, LanguageMaxLength),
                year, runtimeMinutes, posterUrl, backdropUrl, snapshotId, status,
                // Re-clamped and re-capped here like every other snapshot string: this is the boundary,
                // and a field that was bounded on the way into Metadata is still untrusted on the way out.
                [.. (genres ?? []).Select(genre => Text.Truncate(genre, LanguageMaxLength)).OfType<string>()
                    .Where(genre => genre.Length > 0).Take(MaxGenres)],
                Text.Truncate(contentRating, LanguageMaxLength),
                Text.Truncate(overview?.Trim(), OverviewMaxLength));

            await AdoptExternalIdsAsync(work, externalIds, token);
            await dbContext.SaveChangesAsync(token);
            await placement.PlaceExistingAsync(work.Id, token);
        }, cancellationToken);
    }

    /// <summary>
    /// Locks the work's row, then reads it with its external ids. <b>Call it inside a unit of work.</b>
    /// The lock comes first so the read is of the row as the last writer committed it: removal and
    /// enrichment both go through here, and whichever runs second sees what the first did.
    /// <para>
    /// A tracking query hands back an instance the context already tracks without refreshing it, and a
    /// command batch runs several commands in one scope, keeping what each committed unit of work wrote.
    /// That instance is reloaded first, or a value another scope committed since would be invisible here,
    /// and writing the same value back would then look like no change at all.
    /// </para>
    /// </summary>
    private async Task<Work?> LockWorkAsync(Guid workId, CancellationToken cancellationToken)
    {
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM catalog.works WHERE id = {workId} FOR UPDATE", cancellationToken);

        if (dbContext.ChangeTracker.Entries<Work>().FirstOrDefault(entry => entry.Entity.Id == workId) is { } tracked)
        {
            await tracked.ReloadAsync(cancellationToken);
        }

        return await dbContext.Works
            .Include(w => w.ExternalIdentifiers)
            .FirstOrDefaultAsync(w => w.Id == workId, cancellationToken);
    }

    /// <summary>
    /// Adds the snapshot's cross-references the work does not have yet. An id the work already has from
    /// that provider is kept even when the snapshot disagrees: ids are how a re-added title finds its
    /// existing work, so a provider re-linking one is not a reason to move it. An id another work of the
    /// same kind holds stays with that work, because the unique index would refuse it and a refused id
    /// must not cost the rest of the enrichment. A value without the provider's shape is never stored.
    /// <para>
    /// Two enrichments racing for the same id can still both pass the check; the second write then
    /// fails on the index and the command is retried, by which time the check sees the first.
    /// </para>
    /// </summary>
    private async Task AdoptExternalIdsAsync(Work work, IReadOnlyList<ExternalId>? externalIds, CancellationToken cancellationToken)
    {
        // One id per provider: what the work has, plus what this snapshot gives it as it goes.
        var providers = work.ExternalIdentifiers.Select(e => e.Provider).ToHashSet();
        foreach (var candidate in externalIds ?? [])
        {
            var value = candidate.Value.Trim();
            if (!ExternalIdShape.IsValid(candidate.Provider, value) || !providers.Add(candidate.Provider))
            {
                continue;
            }

            // The work has no id from this provider, so any row holding this one belongs to another work.
            var heldElsewhere = await dbContext.ExternalIdentifiers.AnyAsync(
                e => e.Provider == candidate.Provider && e.Value == value && e.Kind == work.Kind, cancellationToken);
            if (heldElsewhere)
            {
                logger.LogInformation(
                    "Work {WorkId} was not given {Provider} id {ExternalId}: another work of the same kind already holds it.",
                    work.Id, candidate.Provider, value);
                continue;
            }

            // Added through the set, not the loaded navigation: a child with its key already assigned that
            // is discovered on a tracked parent is taken for an existing row, and saved as an UPDATE.
            dbContext.ExternalIdentifiers.Add(new ExternalIdentifier
            {
                Id = Uuid7.New(),
                WorkId = work.Id,
                Provider = candidate.Provider,
                Value = value,
                Kind = work.Kind,
            });
        }
    }

    public async Task UpdateWorkArtworkAsync(
        Guid workId,
        string? posterUrl,
        string? backdropUrl,
        CancellationToken cancellationToken = default)
    {
        var work = await dbContext.Works.FirstOrDefaultAsync(w => w.Id == workId, cancellationToken);
        if (work is null)
        {
            return; // unknown work (inter-schema ref, no FK) — nothing to do
        }

        work.UpdateArtwork(posterUrl, backdropUrl);

        // Artwork is a Catalog-internal write; no integration event (nothing downstream depends on it yet).
        await unitOfWork.ExecuteAsync(async token => await dbContext.SaveChangesAsync(token), cancellationToken);
    }
}
