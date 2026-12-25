using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Forgets a folder an administrator removed, a batch at a time: its assets leave the library, its rows
/// go, and the folder's own row goes last. Nothing on the disk is touched, and what people watched stays
/// with the assets, so adding the folder again finds it.
/// </summary>
public sealed class LibraryRootRemoval(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryFileEvents events,
    LibraryCopies copies,
    LibraryFolderOptions options,
    TimeProvider clock,
    ILogger<LibraryRootRemoval> logger)
{
    /// <summary>Removes the next batch. False when no folder is waiting to go, or a scan still has it.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        dbContext.ChangeTracker.Clear();
        var root = await dbContext.LibraryRoots.AsNoTracking()
            .Where(candidate => candidate.RemovalRequestedAt != null
                && !dbContext.LibraryScans.Any(scan => scan.RootId == candidate.Id
                    && (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running)))
            .OrderBy(candidate => candidate.RemovalRequestedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (root is null)
        {
            return false;
        }

        var left = 0;
        await unitOfWork.ExecuteAsync(
            async token =>
            {
                var files = await dbContext.LibraryFiles
                    .Where(file => file.RootId == root.Id)
                    .OrderBy(file => file.Id)
                    .Take(options.BatchSize)
                    .ToListAsync(token);
                left = files.Count;
                foreach (var file in files)
                {
                    await ForgetAsync(root, file, token);
                }

                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);
        dbContext.ChangeTracker.Clear();
        if (left > 0)
        {
            return true;
        }

        await dbContext.LibraryScans.Where(scan => scan.RootId == root.Id).ExecuteDeleteAsync(cancellationToken);
        await dbContext.LibraryRoots.Where(candidate => candidate.Id == root.Id).ExecuteDeleteAsync(cancellationToken);
        logger.LogInformation("The library folder {Name} was removed. Its files were left as they were.", root.Name);
        return true;
    }

    private async Task ForgetAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken)
    {
        if (file.State == LibraryFileState.Registered)
        {
            file.MarkMissing(clock.GetUtcNow());
            await dbContext.SaveChangesAsync(cancellationToken);
            if (!await copies.PromoteAsync(file, cancellationToken))
            {
                await events.ForgottenAsync(root, file, cancellationToken);
            }
        }
        else if (file is { State: LibraryFileState.Missing, ReturnsTo: LibraryFileState.Registered })
        {
            await events.ForgottenAsync(root, file, cancellationToken);
        }

        dbContext.LibraryFiles.Remove(file);
    }
}
