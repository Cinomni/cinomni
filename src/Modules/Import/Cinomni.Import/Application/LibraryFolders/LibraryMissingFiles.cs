using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Lost">What is wrong with the folder itself, when that is why nothing was concluded.</param>
public sealed record ReconcileResult(ScanOutcome Outcome, string? Lost = null);

/// <summary>
/// The second half of a scan: files on record that the disk no longer has.
/// <para>
/// A file is missing only when the folder is certainly there and the filesystem says, about that very
/// path, that there is nothing. A disk that was not mounted looks exactly like a library somebody
/// deleted, so everything that could be a mount problem is asked first, and a loss too large to be
/// ordinary is reported and left for a person to confirm.
/// </para>
/// </summary>
public sealed class LibraryMissingFiles(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ILibraryFileReader reader,
    ILibraryQuery library,
    IManagedLibrary managedLibrary,
    LibraryCopies copies,
    LibraryFileEvents events,
    LibraryMatcher matcher,
    LibraryNameReader names,
    LibraryFolderOptions options,
    TimeProvider clock,
    ILogger<LibraryMissingFiles> logger)
{
    private const int LookBatch = 500;

    /// <summary>Why the folder cannot be scanned, or null when it can.</summary>
    public async Task<string?> FindRootProblemAsync(LibraryRoot root, CancellationToken cancellationToken = default)
    {
        var sight = reader.LookAtFolder(root.Path);
        switch (sight.Status)
        {
            case LibraryFolderStatus.NotFound:
                return "The folder is not there. If it is on another disk or on the network, check that it is mounted.";
            case LibraryFolderStatus.NotADirectory:
                return "There is a file where the folder should be.";
            case LibraryFolderStatus.Unreadable:
                return "The folder cannot be read. Check its permissions, and its disk.";
        }

        if (root.Kind == LibraryRootKind.Managed)
        {
            // The library says itself whether it is there. One that is and has nothing in it was emptied.
            var problem = await managedLibrary.FindProblemAsync(cancellationToken);
            if (problem?.Code is ImportReasons.LibraryUnavailable or ImportReasons.LibraryNotRecognised)
            {
                return problem.Reason;
            }

            if (problem is null)
            {
                return null;
            }
        }

        // An unmounted disk leaves its empty mount point behind.
        return sight.IsEmpty && await dbContext.LibraryFiles.AnyAsync(
            file => file.RootId == root.Id && file.State != LibraryFileState.Missing && file.State != LibraryFileState.Ignored,
            cancellationToken)
            ? "The folder is empty and had files. If it is on another disk or on the network, check that it is mounted."
            : null;
    }

    public async Task<ReconcileResult> ReconcileAsync(
        LibraryScan scan, LibraryRoot root, Func<CancellationToken, Task<bool>> isCancelled, CancellationToken cancellationToken = default)
    {
        if (await FindGoneAsync(root, isCancelled, cancellationToken) is not { } found)
        {
            return new ReconcileResult(ScanOutcome.Cancelled);
        }

        var neverMet = await FindNeverMetAsync(root, cancellationToken);
        var gone = found.Gone;
        var registered = found.Registered + neverMet.Count;
        var registeredGone = found.RegisteredGone + neverMet.Count;
        if (gone.Count == 0 && neverMet.Count == 0)
        {
            return new ReconcileResult(ScanOutcome.Done);
        }

        // Asked again now that something looks gone: it may have been unmounted while this was looking.
        if (await FindRootProblemAsync(root, cancellationToken) is { } problem)
        {
            return new ReconcileResult(ScanOutcome.Failed, problem);
        }

        // The library itself is known by its mark, on whatever disk it is now.
        if (root.Kind == LibraryRootKind.Adopted
            && registeredGone > 0 && registeredGone == registered && await IsOnAnotherDeviceAsync(root, gone, cancellationToken))
        {
            return new ReconcileResult(
                ScanOutcome.Failed,
                "The folder is on another disk than before and none of its files is there. Check that the right one is mounted.");
        }

        if (!scan.MissingConfirmed && registeredGone > options.MassLossFloor && registeredGone > registered * options.MassLossShare)
        {
            logger.LogWarning(
                "Library scan {ScanId}: {Gone} of the {Registered} files of the folder are gone. None was marked missing; an administrator has to confirm it.",
                scan.Id, registeredGone, registered);
            dbContext.ChangeTracker.Clear();
            var row = await dbContext.LibraryScans.FirstAsync(candidate => candidate.Id == scan.Id, cancellationToken);
            row.AskAboutMissing(
                registeredGone, $"{registeredGone} of the {registered} files of this folder are gone. Nothing was changed: confirm that they are really gone.");
            await dbContext.SaveChangesAsync(cancellationToken);
            return new ReconcileResult(ScanOutcome.Done);
        }

        foreach (var ids in gone.Chunk(options.BatchSize))
        {
            if (await isCancelled(cancellationToken))
            {
                return new ReconcileResult(ScanOutcome.Cancelled);
            }

            await MarkAsync(token => MarkBatchAsync(scan.Id, root, ids, token), cancellationToken);
        }

        if (neverMet.Count > 0)
        {
            var session = await matcher.OpenAsync(root.Id, cancellationToken);
            foreach (var ids in neverMet.Chunk(options.BatchSize))
            {
                if (await isCancelled(cancellationToken))
                {
                    return new ReconcileResult(ScanOutcome.Cancelled);
                }

                await MarkAsync(token => MarkNeverMetAsync(scan.Id, root, session, ids, token), cancellationToken);
            }
        }

        return new ReconcileResult(ScanOutcome.Done);
    }

    /// <summary>
    /// The assets the library plays from this folder whose file is gone and was never on record here: a version
    /// without library folders imported it, and it went before the first scan could meet it. Only an import
    /// lands a file without a scan, so only its own library can have them.
    /// </summary>
    private async Task<List<Guid>> FindNeverMetAsync(LibraryRoot root, CancellationToken cancellationToken)
    {
        if (root.Kind != LibraryRootKind.Managed)
        {
            return [];
        }

        var absent = (await library.ListActiveVersionPathsAsync(cancellationToken))
            .Where(version => IsInside(root, version.FullPath) && IsGone(version.FullPath, reason: null))
            .ToList();
        var unknown = new List<Guid>();
        foreach (var versions in absent.Chunk(LookBatch))
        {
            var onRecord = await FindOnRecordAsync(root, [.. versions.Select(version => (version.AssetId, version.FullPath))], cancellationToken);
            unknown.AddRange(versions.Select(version => version.AssetId).Where(asset => !onRecord.Contains(asset)));
        }

        return [.. unknown.Distinct()];
    }

    /// <summary>Which of these assets have a row already, or a path that has one: that row speaks for the file.</summary>
    private async Task<HashSet<Guid>> FindOnRecordAsync(
        LibraryRoot root, IReadOnlyList<(Guid AssetId, string FullPath)> files, CancellationToken cancellationToken)
    {
        var assets = files.Select(file => file.AssetId).ToList();
        var keys = files.Select(file => LibraryFile.KeyOf(root.RelativePathOf(file.FullPath))).ToList();
        var rows = await dbContext.LibraryFiles.AsNoTracking()
            .Where(row => assets.Contains(row.AssetId) || (row.RootId == root.Id && keys.Contains(row.PathKey)))
            .Select(row => new { row.AssetId, row.RootId, row.PathKey })
            .ToListAsync(cancellationToken);
        var knownAssets = rows.Select(row => row.AssetId).ToHashSet();
        var knownKeys = rows.Where(row => row.RootId == root.Id).Select(row => row.PathKey).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. files
                .Where(file => knownAssets.Contains(file.AssetId) || knownKeys.Contains(LibraryFile.KeyOf(root.RelativePathOf(file.FullPath))))
                .Select(file => file.AssetId),
        ];
    }

    private static bool IsInside(LibraryRoot root, string fullPath) =>
        fullPath.StartsWith(Path.TrimEndingDirectorySeparator(root.Path) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>
    /// Looks at the path of every file on record. A path that could not be looked at does not count as
    /// gone, whatever else is. A file somebody left out is not looked for: the decision stays for when it
    /// comes back, and its absence is nobody's concern.
    /// </summary>
    private async Task<GoneFiles?> FindGoneAsync(
        LibraryRoot root, Func<CancellationToken, Task<bool>> isCancelled, CancellationToken cancellationToken)
    {
        var gone = new List<Guid>();
        var registered = 0;
        var registeredGone = 0;
        var after = Guid.Empty;
        while (true)
        {
            var files = await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.RootId == root.Id && file.Id.CompareTo(after) > 0
                    && file.State != LibraryFileState.Missing && file.State != LibraryFileState.Ignored)
                .OrderBy(file => file.Id)
                .Take(LookBatch)
                .Select(file => new { file.Id, file.RelativePath, file.State, file.Reason, file.AssetId, file.AssetRevision })
                .ToListAsync(cancellationToken);
            if (files.Count == 0)
            {
                return new GoneFiles(gone, registered, registeredGone);
            }

            registered += files.Count(file => file.State == LibraryFileState.Registered);
            var absent = files.Where(file => IsGone(root.FullPathOf(file.RelativePath), file.Reason)).ToList();
            var played = absent.Where(file => file.State == LibraryFileState.Registered).ToDictionary(file => file.AssetId, file => file.AssetRevision);
            gone.AddRange(absent.Select(file => file.Id));
            registeredGone += played.Count - (await FindLetGoAsync(played, cancellationToken)).Count;

            after = files[^1].Id;
            if (await isCancelled(cancellationToken))
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A folder nobody may read is on record until it can be read. One whose path is too long can be read
    /// all along, so for that one it is enough that it exists.
    /// </summary>
    private bool IsGone(string fullPath, string? reason) =>
        reader.LookAtFile(fullPath).Status == LibraryFileStatus.Gone
        && !(reason == LibraryReasons.PathTooLong && reader.LookAtFolder(fullPath).Status == LibraryFolderStatus.Available);

    /// <param name="RegisteredGone">Of the files the library plays, how many are gone without Cinomni having replaced them.</param>
    private sealed record GoneFiles(List<Guid> Gone, int Registered, int RegisteredGone);

    /// <summary>
    /// Assets the library itself let go of: an import replaced the file and recycled it, or its title was
    /// removed. That such a file is gone is what was meant to happen, not a loss.
    /// </summary>
    private async Task<HashSet<Guid>> FindLetGoAsync(Dictionary<Guid, int> assets, CancellationToken cancellationToken) =>
        [
            .. (await library.FindFilesOfAssetsAsync(assets.Keys, cancellationToken))
                .Where(asset => asset.State is MediaAssetState.Upgraded or MediaAssetState.Removed && asset.FileRevision >= assets[asset.AssetId])
                .Select(asset => asset.AssetId),
        ];

    private async Task<bool> IsOnAnotherDeviceAsync(LibraryRoot root, List<Guid> gone, CancellationToken cancellationToken)
    {
        var sample = gone.Take(LookBatch).ToList();
        var identities = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => sample.Contains(file.Id) && file.State == LibraryFileState.Registered && file.Identity != null)
            .Select(file => file.Identity!)
            .ToListAsync(cancellationToken);
        var device = reader.LookAtFolder(root.Path).Device;
        return device is not null && identities.Count > 0
            && identities.All(identity => !identity.StartsWith(device + ":", StringComparison.Ordinal));
    }

    private async Task MarkAsync(Func<CancellationToken, Task> mark, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            try
            {
                await unitOfWork.ExecuteAsync(mark, cancellationToken);
                dbContext.ChangeTracker.Clear();
                return;
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // Somebody changed one of these files meanwhile; they are read again.
            }
        }
    }

    /// <summary>
    /// Puts files no scan met on record as missing, so that they are treated like any other: a copy takes over,
    /// the title says that its file is gone, and it is the same file if it comes back.
    /// </summary>
    private async Task MarkNeverMetAsync(
        Guid scanId, LibraryRoot root, LibraryMatchSession session, Guid[] assets, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var tally = new ScanTally();
        // Asked again, right before saying it: an import may have given the title another file meanwhile.
        var held = (await library.FindFilesOfAssetsAsync(assets, cancellationToken))
            .Where(asset => asset.State == MediaAssetState.Active && IsInside(root, asset.FullPath) && IsGone(asset.FullPath, reason: null))
            .ToList();
        var onRecord = await FindOnRecordAsync(root, [.. held.Select(asset => (asset.AssetId, asset.FullPath))], cancellationToken);
        foreach (var asset in held.Where(asset => !onRecord.Contains(asset.AssetId)))
        {
            var file = LibraryFile.Create(root.Id, root.RelativePathOf(asset.FullPath), LibraryFileState.Registered, now);
            file.RecordName(names.Read(file.RelativePath).Name);
            file.Recognise(
                asset.AssetId,
                asset.FileRevision,
                asset.WorkId,
                asset.UnitIds,
                asset.Origin == MediaFileOrigin.Adopted ? LibraryFileOrigin.Adopted : LibraryFileOrigin.Imported,
                session.FindWork(asset.WorkId) is { } work ? LibraryMatchSession.TargetOf(work) : null);
            file.MarkMissing(now);
            dbContext.LibraryFiles.Add(file);
            tally.Missing++;
            await dbContext.SaveChangesAsync(cancellationToken);
            if (!await copies.PromoteAsync(file, cancellationToken))
            {
                await events.MissingAsync(root, file, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var scan = await dbContext.LibraryScans.FirstAsync(row => row.Id == scanId, cancellationToken);
        scan.Advance(tally, cursor: null);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task MarkBatchAsync(Guid scanId, LibraryRoot root, Guid[] ids, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var tally = new ScanTally();
        var files = await dbContext.LibraryFiles.Where(file => ids.Contains(file.Id)).ToListAsync(cancellationToken);
        var letGo = await FindLetGoAsync(
            files.Where(file => file.State == LibraryFileState.Registered).ToDictionary(file => file.AssetId, file => file.AssetRevision),
            cancellationToken);
        foreach (var file in files)
        {
            // Looked at once more, right before saying it: a copy that was being replaced is back by now.
            if (file.State is LibraryFileState.Missing or LibraryFileState.Ignored
                || !IsGone(root.FullPathOf(file.RelativePath), file.Reason))
            {
                continue;
            }

            if (file.State == LibraryFileState.Registered && letGo.Contains(file.AssetId))
            {
                dbContext.LibraryFiles.Remove(file);
            }
            else if (file.State == LibraryFileState.Registered)
            {
                file.MarkMissing(now);
                tally.Missing++;

                // Saved before the copy takes the asset over: one file at a time may be behind it.
                await dbContext.SaveChangesAsync(cancellationToken);
                if (!await copies.PromoteAsync(file, cancellationToken))
                {
                    await events.MissingAsync(root, file, cancellationToken);
                }
            }
            else if (file.MatchLocked || file.State == LibraryFileState.Adopting)
            {
                // Somebody decided something about it, and that has to be there if it comes back.
                file.MarkMissing(now);
                tally.Missing++;
            }
            else
            {
                // Only ever a proposal. If it comes back it is proposed again.
                dbContext.LibraryFiles.Remove(file);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var scan = await dbContext.LibraryScans.FirstAsync(row => row.Id == scanId, cancellationToken);
        scan.Advance(tally, cursor: null);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
