using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>Asks for scans and stops them. The worker is the only one that runs them.</summary>
public sealed class LibraryScanService(ImportDbContext dbContext, LibraryWorkSignal signal, TimeProvider clock)
{
    /// <summary>
    /// Queues a scan of a folder, or answers with the one already under way: two people pressing the
    /// button, or a person and the schedule, are asking for the same thing.
    /// </summary>
    public async Task<Result<LibraryScan>> RequestAsync(
        Guid rootId, LibraryScanTrigger trigger, Guid? requestedBy, CancellationToken cancellationToken = default)
    {
        var root = await dbContext.LibraryRoots.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == rootId, cancellationToken);
        if (root is null || root.RemovalRequestedAt is not null)
        {
            return Result<LibraryScan>.Failure(root is null ? LibraryFolderErrors.RootNotFound : LibraryFolderErrors.RootBeingRemoved);
        }

        return await FindActiveAsync(rootId, cancellationToken) is { } active
            ? Result<LibraryScan>.Success(active)
            : await QueueAsync(rootId, trigger, requestedBy, missingConfirmed: false, cancellationToken)
              ?? Result<LibraryScan>.Failure(LibraryFolderErrors.ScanActive);
    }

    /// <summary>
    /// The administrator says that the many files the last scan did not find really are gone: a new scan
    /// looks again and this time marks them. It looks again because the answer may have changed since.
    /// </summary>
    public async Task<Result<LibraryScan>> ConfirmMissingAsync(
        Guid scanId, Guid? requestedBy, CancellationToken cancellationToken = default)
    {
        var scan = await dbContext.LibraryScans.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == scanId, cancellationToken);
        if (scan is null)
        {
            return Result<LibraryScan>.Failure(LibraryFolderErrors.ScanNotFound);
        }

        var latest = await dbContext.LibraryScans.AsNoTracking()
            .Where(candidate => candidate.RootId == scan.RootId)
            .OrderByDescending(candidate => candidate.CreatedAt)
            .FirstAsync(cancellationToken);
        if (latest.IsActive)
        {
            return Result<LibraryScan>.Failure(LibraryFolderErrors.ScanActive);
        }

        if (scan.MissingUnconfirmed == 0 || latest.Id != scan.Id)
        {
            return Result<LibraryScan>.Failure(LibraryFolderErrors.NothingToConfirm);
        }

        return await QueueAsync(scan.RootId, LibraryScanTrigger.Manual, requestedBy, missingConfirmed: true, cancellationToken)
            ?? Result<LibraryScan>.Failure(LibraryFolderErrors.ScanActive);
    }

    public async Task<Result> CancelAsync(Guid scanId, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();

        // One nobody has started ends here and now. The condition is what keeps this from racing the
        // worker: only one of the two updates finds the row unclaimed.
        var ended = await dbContext.LibraryScans
            .Where(scan => scan.Id == scanId && scan.State == LibraryScanState.Queued && scan.ClaimedAt == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(scan => scan.State, LibraryScanState.Cancelled)
                    .SetProperty(scan => scan.Phase, LibraryScanPhase.Done)
                    .SetProperty(scan => scan.FinishedAt, now),
                cancellationToken);
        if (ended == 1)
        {
            return Result.Success();
        }

        var asked = await dbContext.LibraryScans
            .Where(scan => scan.Id == scanId && (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running))
            .ExecuteUpdateAsync(set => set.SetProperty(scan => scan.CancelRequested, true), cancellationToken);
        if (asked == 1)
        {
            signal.ScanRequested();
            return Result.Success();
        }

        return Result.Failure(await dbContext.LibraryScans.AnyAsync(scan => scan.Id == scanId, cancellationToken)
            ? LibraryFolderErrors.ScanFinished
            : LibraryFolderErrors.ScanNotFound);
    }

    /// <summary>How long a failed scan holds back the next scheduled one, however long the interval is.</summary>
    public static readonly TimeSpan FailedRetryAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Queues a scan for every enabled folder whose last one is older than <paramref name="interval"/>.
    /// Returns how many were queued; a folder with one under way is left to it.
    /// </summary>
    public async Task<int> RequestDueAsync(TimeSpan interval, CancellationToken cancellationToken = default)
    {
        if (interval <= TimeSpan.Zero)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        var since = now - interval;
        // A scan that failed (a disk not mounted yet, say) proves nothing, so it only holds the next one back briefly.
        var retrySince = now - (interval < FailedRetryAfter ? interval : FailedRetryAfter);
        var due = await dbContext.LibraryRoots.AsNoTracking()
            .Where(root => root.Enabled && root.RemovalRequestedAt == null)
            .Where(root => !dbContext.LibraryScans.Any(scan => scan.RootId == root.Id
                && ((scan.State == LibraryScanState.Failed ? scan.CreatedAt > retrySince : scan.CreatedAt > since)
                    || scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running)))
            .Select(root => root.Id)
            .ToListAsync(cancellationToken);

        var queued = 0;
        foreach (var rootId in due)
        {
            if (await QueueAsync(rootId, LibraryScanTrigger.Scheduled, null, missingConfirmed: false, cancellationToken) is not null)
            {
                queued++;
            }
        }

        return queued;
    }

    /// <summary>Null when another request won the race and its scan is already finished or cannot be read.</summary>
    private async Task<Result<LibraryScan>?> QueueAsync(
        Guid rootId, LibraryScanTrigger trigger, Guid? requestedBy, bool missingConfirmed, CancellationToken cancellationToken)
    {
        var expected = await dbContext.LibraryScans.AsNoTracking()
            .Where(scan => scan.RootId == rootId && scan.State == LibraryScanState.Completed)
            .OrderByDescending(scan => scan.CreatedAt)
            .Select(scan => (int?)scan.Seen)
            .FirstOrDefaultAsync(cancellationToken);
        var scan = LibraryScan.Request(rootId, trigger, requestedBy, expected, missingConfirmed, clock.GetUtcNow());
        dbContext.LibraryScans.Add(scan);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (LibraryConflicts.IsConflict(exception))
        {
            // The database allows one active scan per folder, so of two requests at once one ends here.
            dbContext.ChangeTracker.Clear();
            return !missingConfirmed && await FindActiveAsync(rootId, cancellationToken) is { } active
                ? Result<LibraryScan>.Success(active)
                : null;
        }

        signal.ScanRequested();
        return Result<LibraryScan>.Success(scan);
    }

    private Task<LibraryScan?> FindActiveAsync(Guid rootId, CancellationToken cancellationToken) =>
        dbContext.LibraryScans.AsNoTracking()
            .FirstOrDefaultAsync(
                scan => scan.RootId == rootId && (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running),
                cancellationToken);
}
