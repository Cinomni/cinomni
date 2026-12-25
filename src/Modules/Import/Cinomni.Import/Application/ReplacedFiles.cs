using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Sets aside the files an import has replaced when the new one landed under another name. One that lands on
/// the path of the file it replaces sets it aside first, because it needs the path. Here there is no hurry:
/// the new file is in the library and registered before the old one is touched, so an interruption leaves
/// both, or the new one and the old one in the recycle folder.
/// <para>
/// A file goes only when all of this is certain: an import put it there and it is still that content,
/// something else in the library plays everything it holds, and nobody has said anything else about it.
/// In doubt it stays where it is, and the log says why. The scan of the library then lists it as an extra copy.
/// </para>
/// <para>
/// The move is recorded on the job of the import that replaced the file, and saved before the disk is
/// touched. Idempotent: whatever an earlier run did is found on that record and on the disk.
/// </para>
/// </summary>
public sealed class ReplacedFiles(
    ImportDbContext dbContext,
    ILibraryQuery library,
    LibraryPathHolders holders,
    LandedFiles landed,
    IAdoptedFiles adopted,
    IManagedLibrary managedLibrary,
    IImportFileSystem fileSystem,
    LibraryOrganizer organizer,
    ImportOptions options,
    TimeProvider clock,
    ILogger<ReplacedFiles> logger)
{
    private static readonly Error NotMoved = new(
        ImportReasons.FileOperationFailed, "A file that was replaced could not be moved to the recycle folder.");

    /// <summary>
    /// Sets aside what <paramref name="assetId"/> has replaced. A failure is one to try again: the library
    /// cannot be written to at the moment, or a file could not be moved.
    /// </summary>
    public async Task<Result> RecycleAsync(Guid assetId, CancellationToken cancellationToken = default)
    {
        var replaced = await FindReplacedAsync(assetId, cancellationToken);
        if (replaced.Count == 0 || await FindJobAsync(assetId, cancellationToken) is not { } job)
        {
            return Result.Success();
        }

        if (await managedLibrary.FindProblemAsync(cancellationToken) is { } problem)
        {
            return Result.Failure(new Error(problem.Code!, problem.Reason));
        }

        var isDone = true;
        foreach (var file in replaced)
        {
            isDone &= await TryRecycleAsync(job, file, cancellationToken);
        }

        return isDone ? Result.Success() : Result.Failure(NotMoved);
    }

    /// <summary>
    /// The files that played what the asset plays now, until another took over. Not only the last one: a file
    /// with two episodes was let go of with the first, and is not needed any more with the second.
    /// </summary>
    private async Task<IReadOnlyList<TrackedMediaFile>> FindReplacedAsync(Guid assetId, CancellationToken cancellationToken)
    {
        if ((await library.FindFilesOfAssetsAsync([assetId], cancellationToken)).FirstOrDefault() is not { } current)
        {
            return [];
        }

        var replaced = (await library.GetByUnitsAsync(current.UnitIds, cancellationToken))
            .Where(asset => asset.State == MediaAssetState.Upgraded && asset.Id.Value != assetId)
            .Select(asset => asset.Id.Value)
            .ToList();
        return [.. (await library.FindFilesOfAssetsAsync(replaced, cancellationToken)).Where(file => file.Origin == MediaFileOrigin.Imported)];
    }

    /// <summary>The import that landed the asset. One an administrator identified by hand was landed by none.</summary>
    private Task<ImportJob?> FindJobAsync(Guid assetId, CancellationToken cancellationToken) =>
        dbContext.Jobs
            .Include(job => job.Matches)
            .Include(job => job.Operations)
            .FirstOrDefaultAsync(
                job => job.Matches.Any(match => match.AssetId == assetId && match.State == ImportFileMatchState.Registered),
                cancellationToken);

    /// <summary>False when it has to be tried again.</summary>
    private async Task<bool> TryRecycleAsync(ImportJob job, TrackedMediaFile file, CancellationToken cancellationToken)
    {
        var interrupted = job.Operations
            .Where(operation => operation is { Type: FileOperationType.Recycle, Verified: false } && operation.FromPath == file.FullPath)
            .MaxBy(operation => operation.Seq);
        try
        {
            if (fileSystem.Glance(file.FullPath) is not { } judged)
            {
                // Gone, or its disk went away since the library was looked at: that is one to try again.
                if (await managedLibrary.FindProblemAsync(cancellationToken) is not null)
                {
                    return false;
                }

                await SettleAsync(interrupted, cancellationToken);
                return true;
            }

            var content = await fileSystem.ReadContentAsync(file.FullPath, cancellationToken);
            if (await WhyItStaysAsync(job, file, content, cancellationToken) is { } reason)
            {
                logger.LogInformation(
                    "The file of replaced asset {AssetId} stays where it is in the library: {Reason}.", file.AssetId, reason);
                return true;
            }

            return await MoveAsync(job, file, judged, content!, interrupted, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The file of replaced asset {AssetId} could not be moved to the recycle folder.", file.AssetId);
            return false;
        }
    }

    /// <summary>
    /// Finishes the record of a move whose file is not at its old path any more: it was moved before the
    /// process stopped, or somebody has taken it away since.
    /// </summary>
    private async Task SettleAsync(FileOperation? interrupted, CancellationToken cancellationToken)
    {
        if (interrupted is null)
        {
            return;
        }

        if (fileSystem.FileExists(interrupted.ToPath))
        {
            interrupted.MarkVerified();
        }
        else
        {
            interrupted.MarkFailed();
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> MoveAsync(
        ImportJob job,
        TrackedMediaFile file,
        FileGlance judged,
        FileContent content,
        FileOperation? interrupted,
        CancellationToken cancellationToken)
    {
        // An earlier run planned it and did not get to it. It is planned again, because the file ages in the
        // recycle folder from when it gets there; a run that was days ago would have it expire at once.
        var operation = Plan(job, file.FullPath, content, interrupted);
        if (operation is null)
        {
            logger.LogWarning("The file of replaced asset {AssetId} stays in the library: the recycle folder has no name for it.", file.AssetId);
            return true;
        }

        operation.MarkExecuting();
        await dbContext.SaveChangesAsync(cancellationToken);
        try
        {
            // What was judged has to be what is moved: somebody may have put another file there since.
            if (fileSystem.Glance(file.FullPath) == judged)
            {
                await fileSystem.MoveAsync(file.FullPath, operation.ToPath, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            operation.MarkFailed();
            await dbContext.SaveChangesAsync(cancellationToken);
            throw;
        }

        var isMoved = fileSystem.FileExists(operation.ToPath) && !fileSystem.FileExists(file.FullPath);
        if (isMoved)
        {
            operation.MarkVerified();
            logger.LogInformation("Moved the file of replaced asset {AssetId} to the recycle folder.", file.AssetId);
        }
        else
        {
            operation.MarkFailed();
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return isMoved;
    }

    private FileOperation? Plan(ImportJob job, string path, FileContent content, FileOperation? interrupted)
    {
        var now = clock.GetUtcNow();
        if (organizer.FreeRecyclePath(path, now, fileSystem.FileExists) is not { } recyclePath)
        {
            return null;
        }

        if (interrupted is not null)
        {
            interrupted.PlanRecyclingAgain(recyclePath, content, now);
            return interrupted;
        }

        // A child with a key of its own: without being added it would be taken for a row that exists.
        var operation = job.PlanRecycling(path, recyclePath, content, now);
        dbContext.Operations.Add(operation);
        return operation;
    }

    /// <summary>What speaks against setting the file aside, or null when nothing does.</summary>
    private async Task<string?> WhyItStaysAsync(
        ImportJob job, TrackedMediaFile file, FileContent? content, CancellationToken cancellationToken)
    {
        if (PathGuard.Confine(options.LibraryRoot, file.FullPath) is null || IsBehindALink(file.FullPath))
        {
            return "it is not in the library folder itself";
        }

        if (await adopted.IsProtectedAsync(file.FullPath, file.AssetId, cancellationToken))
        {
            return "Cinomni did not put it there";
        }

        if (await holders.IsHeldByAnybodyElseAsync(file.FullPath, file.AssetId, cancellationToken))
        {
            return "somebody else has a use for it";
        }

        // Somebody can have put another file under the same name, and no scan have noticed yet.
        if (content is null
            || !await landed.IsLandedAsync(file.FullPath, [file.AssetId], content, file.AssetId, cancellationToken))
        {
            return "it is not the file that was imported any more";
        }

        if (await HasLandedSinceAsync(job, file.AssetId, cancellationToken))
        {
            return "it landed after the one that took over";
        }

        // Another file can have had this place after the one the asset is about, and with more in it.
        var last = await library.FindFilesAsync([file.FullPath], cancellationToken);
        List<Guid> holds = [.. file.UnitIds.Union(last.SelectMany(other => other.UnitIds))];

        // A file from before the library recorded what each one holds is not known to be replaced in full.
        return file.UnitIds.Count > 0 && await holders.ArePlayedElsewhereAsync(file.FullPath, holds, cancellationToken)
            ? null
            : "nothing else plays all it holds";
    }

    /// <summary>
    /// Whether the asset landed after everything <paramref name="job"/> did. Library heard of the two in the
    /// other order, so it plays the older one; the newer one is not to go because of that.
    /// </summary>
    private Task<bool> HasLandedSinceAsync(ImportJob job, Guid assetId, CancellationToken cancellationToken)
    {
        var landedAt = job.Matches.Max(match => match.LandedAt);
        return dbContext.Matches.AsNoTracking()
            .AnyAsync(match => match.AssetId == assetId && match.LandedAt > landedAt, cancellationToken);
    }

    /// <summary>
    /// A folder inside the library that is a link to another one gives a file two paths, and only one of them
    /// is on record. Moving it by the other would take away what is played.
    /// </summary>
    private bool IsBehindALink(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LibraryRoot));
        var realRoot = PathGuard.RealPath(root);
        return realRoot is null
            || !string.Equals(
                PathGuard.RealPath(path), Path.Combine(realRoot, Path.GetRelativePath(root, path)), PathGuard.Comparison);
    }
}
