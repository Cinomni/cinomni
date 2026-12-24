using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Runs the scans of the library folders: claims a queued one, walks its folder in batches, and then
/// looks for the files the disk no longer has.
/// <para>
/// Reading files and asking providers happens outside any transaction; each batch is then saved in one
/// short unit of work together with the path it reached. So a scan stops within one batch when it is
/// cancelled, and after a restart carries on from the last batch that was saved. A scan proposes: it
/// never registers a file by itself, except in a folder whose administrator switched that on.
/// </para>
/// </summary>
public sealed class LibraryScanner(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ILibraryFileReader reader,
    LibraryFolderFilter filter,
    LibraryMatcher matcher,
    LibraryScanBatch batch,
    LibraryMissingFiles missingFiles,
    LibraryFolderOptions options,
    IReservedFolders reserved,
    LibraryWorkSignal signal,
    TimeProvider clock,
    ILogger<LibraryScanner> logger)
{
    /// <summary>
    /// Entries of any kind read before a batch is closed even though it has few media files, so that a
    /// folder of photographs still saves where it is.
    /// </summary>
    private const int MaxEntriesPerBatch = 5000;

    /// <summary>
    /// Releases every claim. Called once when the worker starts: it is the only owner of claims in this
    /// process, so any claim still standing was left by a run that stopped in the middle.
    /// </summary>
    public Task ReleaseClaimsAsync(CancellationToken cancellationToken = default) =>
        dbContext.LibraryScans
            .Where(scan => scan.ClaimedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(scan => scan.ClaimedAt, (DateTimeOffset?)null), cancellationToken);

    /// <summary>Runs the oldest scan that is waiting. False when there was none, or it was interrupted.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        if (await ClaimNextAsync(cancellationToken) is not { } scanId)
        {
            return false;
        }

        try
        {
            await RunAsync(scanId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down is not this scan's fault: the claim goes back without counting against it.
            await ReleaseAsync(scanId, refund: true);
            throw;
        }
        catch (Exception exception)
        {
            // Whatever a pass did not turn into an outcome. What was saved stays saved; the next pass
            // carries on from there, and LibraryScan.MaxAttempts bounds how often.
            logger.LogError(exception, "Library scan {ScanId} was interrupted; it carries on from where it was.", scanId);
            await ReleaseAsync(scanId, refund: false);

            // "Nothing done", so that the worker waits before it tries again: a database that is down
            // must not use up every attempt in a second.
            return false;
        }

        return true;
    }

    private async Task RunAsync(Guid scanId, CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        var scan = await dbContext.LibraryScans.AsNoTracking().FirstAsync(candidate => candidate.Id == scanId, cancellationToken);
        var root = await dbContext.LibraryRoots.AsNoTracking().FirstAsync(candidate => candidate.Id == scan.RootId, cancellationToken);

        if (await IsCancelledAsync(scanId, cancellationToken))
        {
            await SaveScanAsync(scanId, row => row.Cancel(clock.GetUtcNow()), cancellationToken);
            return;
        }

        if (scan.Attempts > LibraryScan.MaxAttempts)
        {
            await SaveScanAsync(
                scanId,
                row => row.Fail(LibraryReasons.Interrupted, "The scan was interrupted too many times without finishing.", clock.GetUtcNow()),
                cancellationToken);
            return;
        }

        if (await missingFiles.FindRootProblemAsync(root, cancellationToken) is { } problem)
        {
            await FailRootAsync(scanId, problem, cancellationToken);
            return;
        }

        await SaveScanAsync(scanId, row => row.Begin(clock.GetUtcNow()), cancellationToken);
        var outcome = scan.Phase == LibraryScanPhase.Reconciling
            ? ScanOutcome.Done
            : await WalkAsync(scan, root, cancellationToken);
        if (outcome == ScanOutcome.Done)
        {
            await SaveScanAsync(scanId, row => row.BeginReconciling(), cancellationToken);
            (outcome, var lost) = await missingFiles.ReconcileAsync(
                scan, root, token => IsCancelledAsync(scanId, token), cancellationToken);
            if (lost is not null)
            {
                await FailRootAsync(scanId, lost, cancellationToken);
            }
        }

        switch (outcome)
        {
            case ScanOutcome.Cancelled:
                await SaveScanAsync(scanId, row => row.Cancel(clock.GetUtcNow()), cancellationToken);
                logger.LogInformation("Library scan {ScanId} was cancelled.", scanId);
                return;
            case ScanOutcome.Failed:
                return;
        }

        if (root.AutoAdopt)
        {
            await AdoptConfidentAsync(scanId, root.Id, cancellationToken);
        }

        await SaveScanAsync(scanId, row => row.Complete(clock.GetUtcNow()), cancellationToken);
        await PruneAsync(root.Id, cancellationToken);
        await LogSummaryAsync(scanId, cancellationToken);
    }

    /// <summary>The folder is not there to be read. Nothing is concluded about any file in it.</summary>
    private Task FailRootAsync(Guid scanId, string problem, CancellationToken cancellationToken) =>
        SaveScanAsync(scanId, row => row.Fail(LibraryReasons.RootUnavailable, problem, clock.GetUtcNow()), cancellationToken);

    // -- the walk ---------------------------------------------------------------------------------

    private async Task<ScanOutcome> WalkAsync(LibraryScan scan, LibraryRoot root, CancellationToken cancellationToken)
    {
        var session = await matcher.OpenAsync(root.Id, cancellationToken);
        var walk = new LibraryWalk(
            root.Path,
            scan.Cursor,
            filter.SkipFolder,
            filter.SkipFile,
            [.. await ReservedPathsAsync(root, cancellationToken)],
            options.MaxDepth,
            options.MaxPathBytes,
            options.MaxEntriesPerFolder);

        var seen = scan.Seen;
        var tally = new ScanTally();
        var entries = new List<LibraryEntry>(options.BatchSize);
        string? cursor = null;
        var read = 0;
        foreach (var entry in reader.Walk(walk, cancellationToken))
        {
            switch (entry.Kind)
            {
                case LibraryEntryKind.Unreadable when entry.RelativePath.Length == 0:
                    await FailRootAsync(scan.Id, "The folder stopped being readable during the scan.", cancellationToken);
                    return ScanOutcome.Failed;
                case LibraryEntryKind.TooMany:
                    return await FailTooManyAsync(scan.Id, $"One folder has more than {options.MaxEntriesPerFolder} entries.", cancellationToken);
                case LibraryEntryKind.Skipped when entry.Skip is { } reason:
                    tally.LeaveOut(reason, entry.RelativePath);
                    break;
                case LibraryEntryKind.Link:
                    tally.LeaveOut(LibrarySkipReason.Link, entry.RelativePath);
                    break;
                default:
                    entries.Add(entry);
                    seen++;
                    break;
            }

            cursor = entry.RelativePath;
            if (seen > options.MaxFiles)
            {
                return await FailTooManyAsync(
                    scan.Id,
                    $"The folder has more than {options.MaxFiles} media files. Add its subfolders one by one, or raise the limit of files per folder in the server's configuration.",
                    cancellationToken);
            }

            if (entries.Count < options.BatchSize && ++read < MaxEntriesPerBatch)
            {
                continue;
            }

            if (!await batch.SaveAsync(scan.Id, root, session, entries, tally, cursor, token => IsCancelledAsync(scan.Id, token), cancellationToken))
            {
                return ScanOutcome.Cancelled;
            }

            tally = new ScanTally();
            entries.Clear();
            read = 0;
        }

        return await batch.SaveAsync(scan.Id, root, session, entries, tally, cursor, token => IsCancelledAsync(scan.Id, token), cancellationToken)
            ? ScanOutcome.Done
            : ScanOutcome.Cancelled;
    }

    private async Task<ScanOutcome> FailTooManyAsync(Guid scanId, string detail, CancellationToken cancellationToken)
    {
        await SaveScanAsync(scanId, row => row.Fail(LibraryReasons.TooManyFiles, detail, clock.GetUtcNow()), cancellationToken);
        return ScanOutcome.Failed;
    }

    /// <summary>
    /// Folders of Cinomni's own that lie inside this one. A new folder cannot be added that way; the
    /// configuration can still put one there later, and nothing in it is a library file. The library is the
    /// one on record: one that is only configured, over this very folder, does not hide the files in it.
    /// </summary>
    private async Task<IEnumerable<string>> ReservedPathsAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        var library = root.Kind == LibraryRootKind.Managed
            ? null
            : await dbContext.LibraryRoots.AsNoTracking()
                .Where(candidate => candidate.Kind == LibraryRootKind.Managed)
                .Select(candidate => candidate.Path)
                .FirstOrDefaultAsync(cancellationToken);
        return reserved.List().Select(folder => folder.Path)
            .Append(library)
            .OfType<string>()
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
    }

    // -- after the walk ---------------------------------------------------------------------------

    /// <summary>
    /// Accepts every confident identification, in a folder that adopts by itself. Never on its first
    /// scan: that one is the preview, whatever the switch says.
    /// </summary>
    private async Task AdoptConfidentAsync(Guid scanId, Guid rootId, CancellationToken cancellationToken)
    {
        if (!await dbContext.LibraryScans.AnyAsync(
                scan => scan.RootId == rootId && scan.Id != scanId && scan.State == LibraryScanState.Completed, cancellationToken))
        {
            return;
        }

        while (true)
        {
            var accepted = 0;
            await unitOfWork.ExecuteAsync(
                async token =>
                {
                    var files = await dbContext.LibraryFiles
                        .Where(file => file.RootId == rootId && file.State == LibraryFileState.Matched)
                        .OrderBy(file => file.Id)
                        .Take(options.BatchSize)
                        .ToListAsync(token);
                    files.ForEach(file => file.Accept(takesOver: false, clock.GetUtcNow()));
                    accepted = files.Count;

                    var scan = await dbContext.LibraryScans.FirstAsync(row => row.Id == scanId, token);
                    scan.Advance(new ScanTally { Adopted = accepted }, cursor: null);
                    await dbContext.SaveChangesAsync(token);
                },
                cancellationToken);
            dbContext.ChangeTracker.Clear();
            if (accepted == 0)
            {
                signal.AdoptionRequested();
                return;
            }
        }
    }

    private async Task PruneAsync(Guid rootId, CancellationToken cancellationToken)
    {
        var old = await dbContext.LibraryScans.AsNoTracking()
            .Where(scan => scan.RootId == rootId && scan.State != LibraryScanState.Queued && scan.State != LibraryScanState.Running)
            .OrderByDescending(scan => scan.CreatedAt)
            .Skip(options.ScansKept)
            .Select(scan => scan.Id)
            .ToListAsync(cancellationToken);
        if (old.Count > 0)
        {
            await dbContext.LibraryScans.Where(scan => old.Contains(scan.Id)).ExecuteDeleteAsync(cancellationToken);
        }
    }

    private async Task LogSummaryAsync(Guid scanId, CancellationToken cancellationToken)
    {
        var scan = await dbContext.LibraryScans.AsNoTracking().FirstAsync(row => row.Id == scanId, cancellationToken);
        logger.LogInformation(
            "Library scan {ScanId} finished in {Duration}: {Seen} files, {New} new, {Changed} changed, {Moved} moved, {Missing} missing, {NeedsReview} to review, {Failed} unreadable.",
            scanId, scan.FinishedAt - scan.StartedAt, scan.Seen, scan.New, scan.Changed, scan.Moved, scan.Missing, scan.NeedsReview, scan.Failed);
    }

    // -- the row ----------------------------------------------------------------------------------

    private Task<bool> IsCancelledAsync(Guid scanId, CancellationToken cancellationToken) =>
        dbContext.LibraryScans.AsNoTracking()
            .Where(scan => scan.Id == scanId)
            .AnyAsync(
                scan => scan.CancelRequested || dbContext.LibraryRoots.Any(root => root.Id == scan.RootId && root.RemovalRequestedAt != null),
                cancellationToken);

    private async Task SaveScanAsync(Guid scanId, Action<LibraryScan> change, CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        var scan = await dbContext.LibraryScans.FirstAsync(row => row.Id == scanId, cancellationToken);
        change(scan);
        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();
    }

    private async Task<Guid?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var next = await dbContext.LibraryScans.AsNoTracking()
                .Where(scan => (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running) && scan.ClaimedAt == null)
                .OrderBy(scan => scan.CreatedAt)
                .Select(scan => (Guid?)scan.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is not { } scanId)
            {
                return null;
            }

            // A conditional update is the claim: of two workers reading the same row, one updates it and the
            // other updates nothing and looks again.
            var now = clock.GetUtcNow();
            var claimed = await dbContext.LibraryScans
                .Where(scan => scan.Id == scanId
                    && (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running)
                    && scan.ClaimedAt == null)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(scan => scan.ClaimedAt, now).SetProperty(scan => scan.Attempts, scan => scan.Attempts + 1),
                    cancellationToken);
            if (claimed == 1)
            {
                return scanId;
            }
        }
    }

    /// <summary>
    /// Gives a claim back. Not cancellable, and never throws: it runs on the way out of a pass that is
    /// already failing or shutting down, and a claim it cannot release is released by the next start.
    /// </summary>
    private async Task ReleaseAsync(Guid scanId, bool refund)
    {
        try
        {
            dbContext.ChangeTracker.Clear();
            await dbContext.LibraryScans
                .Where(scan => scan.Id == scanId && scan.ClaimedAt != null)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(scan => scan.ClaimedAt, (DateTimeOffset?)null)
                        .SetProperty(scan => scan.Attempts, scan => refund && scan.Attempts > 0 ? scan.Attempts - 1 : scan.Attempts),
                    CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The claim on library scan {ScanId} could not be released; the next start releases it.", scanId);
        }
    }
}

/// <summary>How a phase of a scan ended.</summary>
public enum ScanOutcome
{
    Done = 1,
    Cancelled = 2,

    /// <summary>The scan's row already says why.</summary>
    Failed = 3,
}
