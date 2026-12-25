using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Metadata.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>A title of the disk and the work of the catalogue it is.</summary>
public sealed record LinkedWork(LibraryWork Link, WorkSummary Work);

/// <summary>
/// Gives every adopted title its work in the catalogue, once, and gets the work its artwork and episodes.
/// <para>
/// The provider is asked from here, one title at a time, and not through the queue every module shares: a
/// library of a thousand films would hold up imports and playback for as long as the provider takes.
/// </para>
/// </summary>
public sealed class LibraryWorkLinks(
    ImportDbContext dbContext,
    ICatalogQuery catalogQuery,
    ICatalogCommands catalog,
    IMetadataRefresh refresh,
    IMetadataQuery metadata,
    TimeProvider clock,
    ILogger<LibraryWorkLinks> logger)
{
    /// <summary>How recently a provider must have answered for a failure to be the title's and not the provider's.</summary>
    private static readonly TimeSpan ProviderIsAlive = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The work <paramref name="file"/> belongs to: the one its title already became, one the catalogue
    /// has, or a new one that nobody goes looking for. Safe to repeat after an interruption at any point.
    /// </summary>
    public async Task<Result<LinkedWork>> EnsureAsync(LibraryFile file, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(file.MatchTitle))
        {
            return Result<LinkedWork>.Failure(LibraryFolderErrors.TitleRequired);
        }

        var target = new LibraryTarget(file.Kind, file.MatchTitle, file.MatchYear, file.MatchProvider, file.MatchExternalId, file.WorkId);
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            var key = KeyOf(file);
            var link = await dbContext.LibraryWorks.FirstOrDefaultAsync(row => row.Key == key, cancellationToken);
            var work = await FindAsync(link?.WorkId, target.Kind, cancellationToken)
                ?? await FindAsync(target.WorkId, target.Kind, cancellationToken)
                ?? await FindInCatalogAsync(target, cancellationToken);
            if (work is null)
            {
                var added = await AddAsync(target, cancellationToken);
                if (added.IsFailure)
                {
                    return Result<LinkedWork>.Failure(added.Error);
                }

                work = await FindAsync(added.Value.Value, target.Kind, cancellationToken);
                if (work is null)
                {
                    return Result<LinkedWork>.Failure(LibraryFolderErrors.UnknownTitle);
                }
            }

            if (link?.WorkId == work.Id.Value)
            {
                return Result<LinkedWork>.Success(new LinkedWork(link, work));
            }

            var now = clock.GetUtcNow();
            if (link is null)
            {
                link = LibraryWork.Create(key, target, work.Id.Value, now);
                dbContext.LibraryWorks.Add(link);
            }
            else
            {
                link.PointAt(work.Id.Value, target.Provider, target.ExternalId, now);
            }

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return Result<LinkedWork>.Success(new LinkedWork(link, work));
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // Two files of one title at once; the other one's row is the answer.
            }
        }
    }

    /// <summary>What two files of one title agree on.</summary>
    internal static string KeyOf(LibraryFile file)
    {
        var kind = file.Kind.ToString().ToLowerInvariant();
        var key = file.MatchProvider is not null && file.MatchExternalId is not null
            ? $"{kind}:{file.MatchProvider}:{file.MatchExternalId}"
            : file.WorkId is { } workId
                ? $"{kind}:work:{workId:N}"
                : $"{kind}:title:{LibraryTitles.KeyOf(file.MatchTitle) ?? file.MatchTitle}:{file.MatchYear}";
        return Text.Truncate(key, LibraryWork.KeyMaxLength)!;
    }

    private async Task<WorkSummary?> FindAsync(Guid? workId, LibraryFileKind kind, CancellationToken cancellationToken) =>
        workId is { } id
        && await catalogQuery.GetByIdAsync(new WorkId(id), cancellationToken) is { } work
        && work.Kind == LibraryMatchSession.WorkKindOf(kind)
            ? work
            : null;

    private async Task<WorkSummary?> FindInCatalogAsync(LibraryTarget target, CancellationToken cancellationToken)
    {
        var kind = LibraryMatchSession.WorkKindOf(target.Kind);
        if (ExternalIdOf(target) is { } id)
        {
            return await catalogQuery.FindByExternalIdAsync(id.Provider, id.Value, kind, cancellationToken);
        }

        // A film known only by its file name. This is also how the work is found again when an earlier
        // attempt created it and was interrupted before it could write that down.
        var key = LibraryTitles.KeyOf(target.Title);
        var same = (await catalogQuery.ListAsync(cancellationToken))
            .Where(work => work.Kind == kind && work.Year == target.Year && key is not null && LibraryTitles.KeyOf(work.Title) == key)
            .Take(2)
            .ToList();
        return same.Count == 1 ? same[0] : null;
    }

    private Task<Result<WorkId>> AddAsync(LibraryTarget target, CancellationToken cancellationToken)
    {
        IReadOnlyList<ExternalId> ids = ExternalIdOf(target) is { } id ? [id] : [];

        // Not monitored: having a film is no reason to go looking for it.
        return target.Kind == LibraryFileKind.Series
            ? catalog.AddSeriesAsync(target.Title, target.Year, ids, collection: null, monitored: false, cancellationToken)
            : catalog.AddMovieAsync(target.Title, target.Year, ids, collection: null, monitored: false, cancellationToken);
    }

    private static ExternalId? ExternalIdOf(LibraryTarget target) =>
        target.ExternalId is not null && Enum.TryParse<MetadataProvider>(target.Provider, ignoreCase: true, out var provider)
            ? new ExternalId(provider, target.ExternalId)
            : null;

    // -- artwork and episodes ---------------------------------------------------------------------

    /// <summary>Fetches the record of the next title that is owed one. False when none is due.</summary>
    public async Task<bool> EnrichNextAsync(LibraryFileKind kind, CancellationToken cancellationToken = default)
    {
        dbContext.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var due = await dbContext.LibraryWorks.AsNoTracking()
            .Where(work => work.Enrichment == LibraryEnrichment.Pending && work.Kind == kind && work.NextAttemptAt <= now)
            .OrderBy(work => work.Attempts)
            .ThenBy(work => work.NextAttemptAt)
            .ThenBy(work => work.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (due is null)
        {
            return false;
        }

        if (await catalogQuery.GetByIdAsync(new WorkId(due.WorkId), cancellationToken) is null)
        {
            // Its title was removed from the library meanwhile. The files start again if they are adopted.
            await dbContext.LibraryWorks.Where(work => work.Id == due.Id).ExecuteDeleteAsync(cancellationToken);
            return true;
        }

        var fetchedAt = await FetchAsync(due, cancellationToken);
        var row = await dbContext.LibraryWorks.FirstOrDefaultAsync(work => work.Id == due.Id, cancellationToken);
        if (row is null || row.WorkId != due.WorkId)
        {
            return true;
        }

        if (fetchedAt is { } fetched)
        {
            row.MarkEnriched(fetched);
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }

        row.MarkRefreshFailed(clock.GetUtcNow());
        await dbContext.SaveChangesAsync(cancellationToken);
        await PauseOthersAsync(row, cancellationToken);
        return true;
    }

    /// <summary>When the record now on file was fetched; null when the provider did not give one.</summary>
    private async Task<DateTimeOffset?> FetchAsync(LibraryWork due, CancellationToken cancellationToken)
    {
        // The first time, a record the catalogue already has is good enough. After that somebody is
        // missing something from it, or the provider failed, and its own pacing would refuse to ask.
        var force = due.Attempts > 0 || due.RefreshedAt is not null;
        var before = force ? await metadata.GetLatestSnapshotForWorkAsync(due.WorkId, cancellationToken) : null;
        try
        {
            await refresh.RefreshAsync(
                due.WorkId, due.Provider!, due.ExternalId!, LibraryMatchSession.MediaKindOf(due.Kind), force, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // One title whose record cannot be stored must not hold up all the others.
            logger.LogWarning(exception, "The metadata of the adopted work {WorkId} could not be fetched.", due.WorkId);
            return null;
        }

        var snapshot = await metadata.GetLatestSnapshotForWorkAsync(due.WorkId, cancellationToken);
        return snapshot is not null && snapshot.Id != before?.Id ? snapshot.FetchedAt : null;
    }

    /// <summary>
    /// When the provider has not answered about any title lately, the others wait as well: asking for each
    /// of a thousand films would only tell a thousand times that it is down.
    /// </summary>
    private async Task PauseOthersAsync(LibraryWork failed, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var since = now - ProviderIsAlive;
        if (await dbContext.LibraryWorks.AnyAsync(work => work.Provider == failed.Provider && work.RefreshedAt > since, cancellationToken))
        {
            return;
        }

        var until = now + LibraryWork.DelayAfter(failed.Attempts);
        await dbContext.LibraryWorks
            .Where(work => work.Enrichment == LibraryEnrichment.Pending
                && work.Provider == failed.Provider
                && work.Id != failed.Id
                && work.NextAttemptAt < until)
            .ExecuteUpdateAsync(set => set.SetProperty(work => work.NextAttemptAt, until), cancellationToken);
    }

    /// <summary>Asks the provider for a title again, now.</summary>
    public async Task AskAgainAsync(Guid linkId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.LibraryWorks.FirstOrDefaultAsync(work => work.Id == linkId, cancellationToken);
        if (row is not null)
        {
            row.AskAgain(clock.GetUtcNow());
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}
