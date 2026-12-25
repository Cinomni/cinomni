using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Returns to their place the files an import had set aside to make room and was cut short before anything
/// landed there. Whether it still lands is not known: its goal may be over or its download gone, and until then
/// the title has nothing to play and its only copy ages in the recycle folder.
/// <para>
/// Every run of an import starts with it, and a scheduled round does it for the imports that ended without
/// another run. What could not be put back, because the disk is away, stays written down for the next round.
/// </para>
/// </summary>
public sealed class InterruptedReplacements(
    ImportDbContext dbContext,
    OperationsUnderWay underWay,
    IManagedLibrary managedLibrary,
    ILibraryQuery library,
    IImportFileSystem fileSystem,
    ImportOptions options,
    ILogger<InterruptedReplacements> logger)
{
    /// <summary>Puts back what the imports left that nobody is going to run again.</summary>
    public async Task PutBackAsync(CancellationToken cancellationToken = default)
    {
        var ended = await dbContext.OperationsUnderWay.AsNoTracking()
            .Where(operation => operation.Type == FileOperationType.Recycle
                && dbContext.Jobs.Any(job => job.Id == operation.ImportJobId && !LandedFiles.UnderWay.Contains(job.State)))
            .Select(operation => operation.ImportJobId)
            .Distinct()
            .ToListAsync(cancellationToken);
        foreach (var id in ended)
        {
            dbContext.ChangeTracker.Clear();
            if (await dbContext.Jobs.Include(job => job.Operations).FirstOrDefaultAsync(job => job.Id == id, cancellationToken) is { } job)
            {
                await PutBackAsync(job, isOver: true, cancellationToken);
            }
        }

        dbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// The files in the recycle folder that may still go back, which nobody may empty it of: a file can have
    /// waited there for its disk longer than files are kept.
    /// </summary>
    public async Task<IReadOnlyCollection<string>> ListWaitingAsync(CancellationToken cancellationToken = default) =>
        [.. (await dbContext.OperationsUnderWay.AsNoTracking()
                .Where(operation => operation.Type == FileOperationType.Recycle)
                .ToListAsync(cancellationToken))
            .Select(operation => PlaceOf(operation).To)];

    /// <summary>
    /// Where the two names of a file that was set aside are now. The library may have been moved since, with
    /// what is in it as it was.
    /// </summary>
    internal (string From, string To) PlaceOf(OperationUnderWay operation)
    {
        var recycled = Path.GetFileName(operation.ToPath);
        if (Path.GetDirectoryName(Path.GetDirectoryName(operation.ToPath)) is not { Length: > 0 } root
            || !FolderOverlap.Contains(root, operation.FromPath))
        {
            return (operation.FromPath, operation.ToPath);
        }

        var library = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LibraryRoot));
        return string.Equals(root, library, PathGuard.Comparison)
            ? (operation.FromPath, operation.ToPath)
            : (Path.Combine(library, Path.GetRelativePath(root, operation.FromPath)),
                Path.Combine(library, Path.GetFileName(Path.GetDirectoryName(operation.ToPath)!), recycled));
    }

    /// <summary>
    /// Puts back what earlier runs of <paramref name="job"/> had set aside. False when something is still to go
    /// back and could not.
    /// </summary>
    /// <param name="isOver">
    /// The job is not run again. While it is, a file whose place has been taken is left to that run, which
    /// knows whether it is the one that landed.
    /// </param>
    public async Task<bool> PutBackAsync(ImportJob job, bool isOver, CancellationToken cancellationToken = default)
    {
        var setAside = (await underWay.ListAsync(job.Id, cancellationToken))
            .Where(operation => operation.Type is FileOperationType.Recycle)
            .ToList();
        if (setAside.Count == 0)
        {
            return true;
        }

        if (await managedLibrary.FindProblemAsync(cancellationToken) is not null)
        {
            // Without its disk everything looks gone, and nothing may be forgotten because of that.
            return false;
        }

        var isDone = true;
        foreach (var operation in setAside)
        {
            isDone &= await TryPutBackAsync(job, operation, isOver, cancellationToken);
        }

        return isDone;
    }

    private async Task<bool> TryPutBackAsync(
        ImportJob job, OperationUnderWay operation, bool isOver, CancellationToken cancellationToken)
    {
        var (from, to) = PlaceOf(operation);
        if (PathGuard.Confine(options.LibraryRoot, from) is null || PathGuard.Confine(options.LibraryRoot, to) is null)
        {
            logger.LogWarning("Import job {JobId} had set a file aside outside the library of now; it stays where it is.", job.Id);
            return true;
        }

        try
        {
            var there = fileSystem.Glance(from);
            var recycled = fileSystem.Glance(to);
            if (there is not null)
            {
                if (recycled is not null && (recycled.Identity is null || recycled.Identity != there.Identity))
                {
                    // Something took its place.
                    return !isOver || await EndAsync(job, operation, wasSetAside: true, cancellationToken);
                }

                // It was never moved, or it is back already.
                return await EndAsync(job, operation, wasSetAside: false, cancellationToken);
            }

            if (recycled is null && await managedLibrary.FindProblemAsync(cancellationToken) is not null)
            {
                // Its disk went away since the library was looked at.
                return false;
            }

            if (recycled is null
                || !IsTheSame(await fileSystem.ReadContentAsync(to, cancellationToken), operation)
                || await IsNotNeededAsync(operation.FromPath, from, cancellationToken))
            {
                return await EndAsync(job, operation, wasSetAside: true, cancellationToken);
            }

            await fileSystem.EnsureDirectoryAsync(Path.GetDirectoryName(from)!, cancellationToken);
            await fileSystem.MoveAsync(to, from, cancellationToken);
            if (!fileSystem.FileExists(from))
            {
                // A move of what is not there does nothing, and so it looks when the disk has just gone.
                return false;
            }

            logger.LogInformation(
                "Import job {JobId} was cut short after it had set a file aside; the file is back in its place.", job.Id);
            return await EndAsync(job, operation, wasSetAside: false, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception, "Import job {JobId} could not put back a file it had set aside; it is in the recycle folder.", job.Id);
            return false;
        }
    }

    private static bool IsTheSame(FileContent? content, OperationUnderWay operation) =>
        content is not null
        && content.Fingerprint == operation.Fingerprint
        && (content.WrittenAt - operation.ContentWrittenAt).Duration() <= LandedFile.TimeTolerance;

    /// <summary>Its title was removed, or plays something else by now.</summary>
    private async Task<bool> IsNotNeededAsync(string recorded, string path, CancellationToken cancellationToken)
    {
        var holders = await library.FindFilesAsync([recorded, path], cancellationToken);
        return holders.Count > 0 && holders.All(file => file.State is MediaAssetState.Removed or MediaAssetState.Upgraded);
    }

    /// <summary>
    /// Moves what was written down in advance to the job's own record. A file that stays set aside is told there:
    /// whoever takes it out of the recycle folder makes it theirs.
    /// </summary>
    private async Task<bool> EndAsync(
        ImportJob job, OperationUnderWay operation, bool wasSetAside, CancellationToken cancellationToken)
    {
        var recorded = job.Operations.FirstOrDefault(known =>
            known.Type is FileOperationType.Recycle && Path.GetFileName(known.ToPath) == Path.GetFileName(operation.ToPath));
        if (wasSetAside && recorded is null)
        {
            var (from, to) = PlaceOf(operation);
            recorded = job.RecordSetAside(
                from,
                to,
                new FileContent(operation.Fingerprint, operation.ContentWrittenAt),
                operation.StartedAt);
            dbContext.Operations.Add(recorded);
        }
        else if (!wasSetAside)
        {
            recorded?.MarkRolledBack();
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await underWay.EndAsync(job.Id, [operation.ToPath], cancellationToken);
        return true;
    }
}
