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
            .Where(operation => operation.Type is FileOperationType.Recycle
                && PathGuard.Confine(options.LibraryRoot, operation.FromPath) is not null)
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
        try
        {
            var there = fileSystem.Glance(operation.FromPath);
            var recycled = fileSystem.Glance(operation.ToPath);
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

            if (recycled is null
                || !IsTheSame(await fileSystem.ReadContentAsync(operation.ToPath, cancellationToken), operation)
                || await IsNotNeededAsync(operation.FromPath, cancellationToken))
            {
                return await EndAsync(job, operation, wasSetAside: true, cancellationToken);
            }

            await fileSystem.EnsureDirectoryAsync(Path.GetDirectoryName(operation.FromPath)!, cancellationToken);
            await fileSystem.MoveAsync(operation.ToPath, operation.FromPath, cancellationToken);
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
    private async Task<bool> IsNotNeededAsync(string path, CancellationToken cancellationToken) =>
        (await library.FindFilesAsync([path], cancellationToken)).FirstOrDefault()?.State
            is MediaAssetState.Removed or MediaAssetState.Upgraded;

    /// <summary>
    /// Moves what was written down in advance to the job's own record. A file that stays set aside is told there:
    /// whoever takes it out of the recycle folder makes it theirs.
    /// </summary>
    private async Task<bool> EndAsync(
        ImportJob job, OperationUnderWay operation, bool wasSetAside, CancellationToken cancellationToken)
    {
        var recorded = job.Operations.FirstOrDefault(known =>
            known.Type is FileOperationType.Recycle && known.ToPath == operation.ToPath);
        if (wasSetAside && recorded is null)
        {
            recorded = job.RecordSetAside(
                operation.FromPath,
                operation.ToPath,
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
