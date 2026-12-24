using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Deletes the library files of a work an administrator removed from the catalog together with its files.
/// Import does it because Import put them there and owns the library root; the paths come from Library's
/// record of what it holds for the work, the copies an upgrade left under another name included, and from
/// Import's own of the files that were given to it.
/// <para>
/// It may run hours after it was asked for, and again when somebody repeats it, so nothing that was true then
/// is believed now. Every file is decided on and deleted while its row is locked: it goes only if it lies
/// inside the library root with symbolic links resolved, nobody else has it, and it still holds what an
/// import put there. A copy in the recycle folder is the household's to empty.
/// </para>
/// <para>
/// Idempotent: a file already gone is not an error, so a redelivered command deletes what is left. A file
/// that has to go and could not be deleted is a failure, so that the command is tried again and in the end
/// shown to somebody, and is never taken for done.
/// </para>
/// </summary>
public sealed class WorkFileRemoval(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ILibraryQuery library,
    IImportFileSystem fileSystem,
    ILibraryFileReader reader,
    IAdoptedFiles adopted,
    LandedFiles landed,
    IManagedLibrary managedLibrary,
    ImportOptions options,
    TimeProvider clock,
    ILogger<WorkFileRemoval> logger)
{
    private static readonly Error Unavailable = new(
        ImportReasons.LibraryUnavailable,
        "The library folder is missing or empty, as it is while its disk is not mounted. Its files are deleted once it is back.");

    public async Task<Result> RemoveAsync(Guid workId, CancellationToken cancellationToken = default)
    {
        if (await managedLibrary.FindProblemAsync(cancellationToken) is { } problem)
        {
            return Result.Failure(new Error(problem.Code!, problem.Reason));
        }

        var folder = await dbContext.LibraryRoots.AsNoTracking()
            .FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, cancellationToken);
        var imported = await ListImportedAsync(workId, folder, cancellationToken);
        if (imported.Count == 0)
        {
            return Result.Success();
        }

        if (IsLibraryAway())
        {
            return Result.Failure(Unavailable);
        }

        var outcomes = new List<Outcome>(imported.Count);
        foreach (var (path, assets) in imported)
        {
            outcomes.Add(await TryRemoveAsync(new Candidate(workId, path, assets, folder), cancellationToken));
        }

        var failed = outcomes.Count(outcome => outcome == Outcome.Failed);
        logger.LogInformation(
            "Deleted {Count} library files of removed work {WorkId}; {Left} were left where they are and {Failed} could not be deleted.",
            outcomes.Count(outcome => outcome == Outcome.Deleted),
            workId,
            outcomes.Count(outcome => outcome == Outcome.Kept),
            failed);
        return failed == 0
            ? Result.Success()
            : Result.Failure(new Error(
                ImportReasons.FileOperationFailed,
                $"{failed} of the {outcomes.Count} files of a removed title could not be deleted. The server's log says why for each of them."));
    }

    private enum Outcome
    {
        Deleted,

        /// <summary>It is there and stays: it is not, or no longer, the title's to take along.</summary>
        Kept,

        Gone,

        /// <summary>It has to go and is still there, or nobody can tell.</summary>
        Failed,
    }

    /// <param name="WorkId">The title that was removed.</param>
    /// <param name="Path">Where there was a file of it.</param>
    /// <param name="Assets">What that file was to Library. An upgrade that took the place of an earlier copy makes it two.</param>
    /// <param name="Folder">The folder the library is, or null when no scan ever had one to look in.</param>
    private sealed record Candidate(Guid WorkId, string Path, IReadOnlyList<Guid> Assets, LibraryRoot? Folder);

    private bool IsLibraryAway() => !fileSystem.RootAccessible(options.LibraryRoot) || fileSystem.RootIsEmpty(options.LibraryRoot);

    /// <summary>
    /// Every path at which Library ever had a file that Import landed for the title, and every one that is on
    /// record as an import of the title without Library knowing.
    /// </summary>
    private async Task<Dictionary<string, List<Guid>>> ListImportedAsync(
        Guid workId, LibraryRoot? folder, CancellationToken cancellationToken)
    {
        var imported = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var asset in await library.GetByWorkAsync(workId, cancellationToken))
        {
            var versions = (await library.GetAsync(asset.Id, cancellationToken))?.Versions ?? [];
            foreach (var version in versions.Where(version => version.Origin == MediaFileOrigin.Imported))
            {
                if (!imported.TryGetValue(version.FullPath, out var assets))
                {
                    imported[version.FullPath] = assets = [];
                }

                assets.Add(asset.Id.Value);
            }
        }

        foreach (var path in folder is null ? [] : await ListOnRecordAsync(workId, folder, cancellationToken))
        {
            imported.TryAdd(path, []);
        }

        return imported;
    }

    /// <summary>
    /// The imported files the library folder has for the title: those that landed for it, wherever the folder
    /// is now, and those somebody said are of it, an extra copy that never played included. What a scan only
    /// takes for the title's is a proposal.
    /// </summary>
    private async Task<IReadOnlyList<string>> ListOnRecordAsync(Guid workId, LibraryRoot folder, CancellationToken cancellationToken)
    {
        var files = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.RootId == folder.Id && file.Origin == LibraryFileOrigin.Imported && file.Fingerprint != null
                && (file.WorkId == workId || file.LetGoByWorkId == workId))
            .ToListAsync(cancellationToken);
        if (files.Count == 0)
        {
            return [];
        }

        var contents = await landed.FindContentsAsync(workId, cancellationToken);
        return
        [
            .. files.Where(file => file.IsImportOf(workId) && (file.MatchLocked || contents.Contains(file.Fingerprint!)))
                .Select(file => folder.FullPathOf(file.RelativePath)),
        ];
    }

    /// <summary>One file that cannot be deleted does not keep the others from going.</summary>
    private async Task<Outcome> TryRemoveAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            return PathGuard.Confine(options.LibraryRoot, candidate.Path) is { } confined
                ? await RemoveAsync(candidate with { Path = confined }, cancellationToken)
                : await RemoveOutsideAsync(candidate, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception, "Could not delete {Path} of removed work {WorkId}. It is tried again.", candidate.Path, candidate.WorkId);
            return Outcome.Failed;
        }
    }

    /// <summary>
    /// A path that leads out of the library is never followed: it was stored wrong, or the library was
    /// somewhere else then. When nothing is there any more the file may have come along to where the library is
    /// now. A folder that was adopted since is not Cinomni's to delete from, and that is no failure. Any other
    /// file that is still there is for somebody to look at.
    /// </summary>
    private async Task<Outcome> RemoveOutsideAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        var isGone = reader.LookAtFile(candidate.Path).Status == LibraryFileStatus.Gone;
        if (isGone && await FindMovedAsync(candidate, cancellationToken) is { } moved)
        {
            return await RemoveAsync(candidate with { Path = moved }, cancellationToken);
        }

        var (outcome, standing) = isGone
            ? (Outcome.Gone, "Nothing is there, and the library does not have the file in the same place.")
            : await adopted.IsProtectedAsync(candidate.Path, cancellationToken)
                ? (Outcome.Kept, "It is in a folder that Cinomni only adopts files from.")
                : (Outcome.Failed, "It is still there.");
        logger.LogWarning(
            "Not deleting a file of removed work {WorkId}: its stored path is outside the library root. {Standing}",
            candidate.WorkId,
            standing);
        return outcome;
    }

    /// <summary>
    /// The same file in the same place of the folder the library is in now, as a library that was moved has
    /// it. Nobody knows which part of the old path was the folder, so every part is tried, and only the content
    /// says that it is the file.
    /// </summary>
    private async Task<string?> FindMovedAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        var record = await landed.ReadAsync([], candidate.Assets, cancellationToken);
        for (var at = candidate.Path.IndexOf('/', 1); at > 0; at = candidate.Path.IndexOf('/', at + 1))
        {
            if (PathGuard.Confine(options.LibraryRoot, options.LibraryRoot.TrimEnd('/') + candidate.Path[at..]) is { } path
                && reader.LookAtFile(path).Status == LibraryFileStatus.Present
                && record.Holds(path, candidate.Assets, await fileSystem.ComputeFingerprintAsync(path, cancellationToken)) == true)
            {
                return path;
            }
        }

        return null;
    }

    private async Task<Outcome> RemoveAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            try
            {
                return await unitOfWork.RunAsync(token => RemoveUnderLockAsync(candidate, token), cancellationToken);
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // A scan recorded the file at this very moment. What it says about it is asked now.
            }
        }
    }

    private async Task<Outcome> RemoveUnderLockAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.Folder is not { } folder)
        {
            // No scan has a folder to look in, so there is nobody to wait for.
            return await DecideAndRemoveAsync(candidate, file: null, cancellationToken);
        }

        var (file, isOnRecord) = await dbContext.LockFileAsync(
            folder.Id, folder.RelativePathOf(candidate.Path), clock.GetUtcNow(), cancellationToken);
        var outcome = await DecideAndRemoveAsync(candidate, isOnRecord ? file : null, cancellationToken);
        if (!isOnRecord || outcome == Outcome.Deleted || (outcome == Outcome.Gone && file.IsImportOf(candidate.WorkId)))
        {
            dbContext.LibraryFiles.Remove(file);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return outcome;
    }

    private async Task<Outcome> DecideAndRemoveAsync(Candidate candidate, LibraryFile? file, CancellationToken cancellationToken)
    {
        switch (reader.LookAtFile(candidate.Path).Status)
        {
            case LibraryFileStatus.Unknown:
                throw new IOException("Nobody can tell whether the file is there. Check its folder's permissions, and its disk.");
            case LibraryFileStatus.Gone:
                // The disk may have gone since the first look, and with it everything on it.
                return IsLibraryAway() ? throw new IOException(Unavailable.Message) : Outcome.Gone;
        }

        if (await FindReasonToKeepAsync(candidate, file, cancellationToken) is { } reason)
        {
            logger.LogInformation(
                "Left {Path} where it is when work {WorkId} was removed with its files: {Reason}.", candidate.Path, candidate.WorkId, reason);
            return Outcome.Kept;
        }

        await fileSystem.DeleteAsync(candidate.Path, cancellationToken);
        return Outcome.Deleted;
    }

    /// <summary>Why the file is not the removed title's to take along, by everything that is on record about it now.</summary>
    private async Task<string?> FindReasonToKeepAsync(Candidate candidate, LibraryFile? file, CancellationToken cancellationToken)
    {
        if (file is { Origin: LibraryFileOrigin.Imported } && !file.IsImportOf(candidate.WorkId))
        {
            return "it belongs to another title, was left out, or is waiting for somebody to say whose it is";
        }

        // Whoever Library had there last, unless somebody gave the file to this title since.
        var held = (await library.FindFilesAsync([candidate.Path], cancellationToken)).FirstOrDefault();
        if (held is not null && held.WorkId != candidate.WorkId && !(file is { MatchLocked: true } && IsLetGo(held)))
        {
            return "the library has it for another title";
        }

        if (await IsLandingOfAnotherTitleAsync(candidate, cancellationToken))
        {
            return "another title was imported there, and the library has not heard of it yet";
        }

        if (await adopted.IsProtectedAsync(candidate.Path, cancellationToken))
        {
            return "Cinomni did not put it there";
        }

        // What the imports wrote down goes before what a scan read: that may have been another file already.
        var fingerprint = await fileSystem.ComputeFingerprintAsync(candidate.Path, cancellationToken);
        var isLanded = await landed.IsLandedAsync(candidate.Path, candidate.Assets, candidate.WorkId, fingerprint, cancellationToken: cancellationToken)
            ?? (file is { Origin: LibraryFileOrigin.Imported } && file.Fingerprint == fingerprint);
        return isLanded ? null : "it is not the file that was imported";
    }

    private static bool IsLetGo(TrackedMediaFile held) => held.State is MediaAssetState.Upgraded or MediaAssetState.Removed;

    private async Task<bool> IsLandingOfAnotherTitleAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        var others = (await landed.ReadAsync([candidate.Path], [], cancellationToken)).Landings
            .Where(landing => landing.WorkId != candidate.WorkId)
            .Select(landing => landing.AssetId)
            .ToHashSet();
        return others.Count > 0 && (await library.FindFilesOfAssetsAsync(others, cancellationToken)).Count < others.Count;
    }
}
