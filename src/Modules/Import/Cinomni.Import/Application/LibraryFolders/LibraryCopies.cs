using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>Finds another copy to play when the file the library was playing is no longer there.</summary>
public sealed class LibraryCopies(
    ImportDbContext dbContext,
    LibraryRivals rivals,
    LibraryFileEvents events,
    ILibraryFileReader reader,
    ILogger<LibraryCopies> logger)
{
    /// <summary>
    /// Another copy of the same film or episodes takes over the asset of <paramref name="lost"/>, so the
    /// title keeps playing and nobody loses their place. The best one, when there are several. False when
    /// there is none. Called inside a unit of work, once <paramref name="lost"/> is saved as no longer
    /// registered: one file at a time may be behind an asset.
    /// </summary>
    public async Task<bool> PromoteAsync(LibraryFile lost, CancellationToken cancellationToken)
    {
        var copies = await rivals.FilesLikeAsync(lost, [LibraryFileState.Duplicate], cancellationToken);
        if (copies.Count == 0 || lost.WorkId is not { } workId)
        {
            return false;
        }

        var roots = await dbContext.LibraryRoots.AsNoTracking().ToDictionaryAsync(root => root.Id, cancellationToken);
        var best = copies
            .Where(copy => LibraryRivals.HoldsTheSame(copy, lost) && copy.MediaInfoJson is not null)
            .Where(copy => roots.TryGetValue(copy.RootId, out var root)
                && root.RemovalRequestedAt is null
                && reader.LookAtFile(root.FullPathOf(copy.RelativePath)) is { Status: LibraryFileStatus.Present } sight
                && sight.Size == copy.Size)
            .OrderByDescending(PixelsOf)
            .ThenByDescending(copy => copy.Size)
            .FirstOrDefault();
        if (best is null)
        {
            return false;
        }

        best.TakeAssetFrom(lost);
        best.Register(workId, lost.UnitIds);
        lost.ReturnAsCopy();
        await dbContext.SaveChangesAsync(cancellationToken);
        await events.ReplacedAsync(roots[best.RootId], best, cancellationToken);
        logger.LogInformation(
            "Another copy of work {WorkId} took over from a file that is gone (asset {AssetId}).", workId, best.AssetId);
        return true;
    }

    private static long PixelsOf(LibraryFile file) =>
        file.ReadMediaInfo()?.Streams
            .Where(stream => stream.Kind == MediaStreamKind.Video)
            .Select(stream => (long)(stream.Width ?? 0) * (stream.Height ?? 0))
            .DefaultIfEmpty()
            .Max() ?? 0;
}
