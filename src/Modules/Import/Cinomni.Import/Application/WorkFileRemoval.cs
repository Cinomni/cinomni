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
/// record of what it holds for the work, the copies an upgrade left under another name included.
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

        var imported = await ListImportedAsync(workId, cancellationToken);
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
            outcomes.Add(await TryRemoveAsync(new Candidate(workId, path, assets), cancellationToken));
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
    /// <param name="Path">Where Library had a file of it.</param>
    /// <param name="Assets">What that file was to Library. An upgrade that took the place of an earlier copy makes it two.</param>
    private sealed record Candidate(Guid WorkId, string Path, IReadOnlyList<Guid> Assets);

    private bool IsLibraryAway() => !fileSystem.RootAccessible(options.LibraryRoot) || fileSystem.RootIsEmpty(options.LibraryRoot);

    /// <summary>Every path at which Library ever had a file that Import landed for the title.</summary>
    private async Task<Dictionary<string, List<Guid>>> ListImportedAsync(Guid workId, CancellationToken cancellationToken)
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

        return imported;
    }

    /// <summary>One file that cannot be deleted does not keep the others from going.</summary>
    private async Task<Outcome> TryRemoveAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            return PathGuard.Confine(options.LibraryRoot, candidate.Path) is { } confined
                ? await RemoveAsync(candidate with { Path = confined }, cancellationToken)
                : LeaveOutside(candidate);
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
    /// somewhere else then. If a file is there it is for somebody to look at.
    /// </summary>
    private Outcome LeaveOutside(Candidate candidate)
    {
        var isGone = reader.LookAtFile(candidate.Path).Status == LibraryFileStatus.Gone;
        logger.LogWarning(
            "Not deleting a file of removed work {WorkId}: its stored path is outside the library root. {Standing}",
            candidate.WorkId,
            isGone ? "Nothing is there." : "It is still there.");
        return isGone ? Outcome.Gone : Outcome.Failed;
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
        var folder = await dbContext.LibraryRoots.AsNoTracking()
            .FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, cancellationToken);
        if (folder is null)
        {
            // No scan has a folder to look in, so there is nobody to wait for.
            return await DecideAndRemoveAsync(candidate, file: null, cancellationToken);
        }

        var (file, isOnRecord) = await dbContext.LockFileAsync(
            folder.Id, folder.RelativePathOf(candidate.Path), clock.GetUtcNow(), cancellationToken);
        var outcome = await DecideAndRemoveAsync(candidate, isOnRecord ? file : null, cancellationToken);
        if (!isOnRecord || outcome == Outcome.Deleted || (outcome == Outcome.Gone && IsTheTitles(file, candidate)))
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
        if (file is { Origin: LibraryFileOrigin.Imported } && !IsTheTitles(file, candidate))
        {
            return "it belongs to another title, or is waiting for somebody to say to which";
        }

        // Whoever Library had there last. The file may have been given to another title and that one be
        // removed as well since, without its files.
        var held = (await library.FindFilesAsync([candidate.Path], cancellationToken)).FirstOrDefault();
        if (held is not null && held.WorkId != candidate.WorkId)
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

        var fingerprint = await fileSystem.ComputeFingerprintAsync(candidate.Path, cancellationToken);
        return (file is { Origin: LibraryFileOrigin.Imported } && file.Fingerprint == fingerprint)
            || await landed.IsLandedAsync(candidate.Path, candidate.Assets, candidate.WorkId, fingerprint, cancellationToken) == true
                ? null
                : "it is not the file that was imported";
    }

    private async Task<bool> IsLandingOfAnotherTitleAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        var others = (await landed.ReadAsync([candidate.Path], [], cancellationToken)).Landings
            .Where(landing => landing.WorkId != candidate.WorkId)
            .Select(landing => landing.AssetId)
            .ToHashSet();
        return others.Count > 0 && (await library.FindFilesOfAssetsAsync(others, cancellationToken)).Count < others.Count;
    }

    /// <summary>
    /// Whether it is on record as an import of the removed title still, or as left out, which is what such a
    /// file is from then on: nobody's, until somebody takes it back.
    /// </summary>
    private static bool IsTheTitles(LibraryFile file, Candidate candidate) =>
        file.Origin == LibraryFileOrigin.Imported
        && (file.WorkId == candidate.WorkId
            || (file.WorkId is null && (file.State == LibraryFileState.Ignored
                || file is { State: LibraryFileState.Missing, ReturnsTo: LibraryFileState.Ignored })));
}
