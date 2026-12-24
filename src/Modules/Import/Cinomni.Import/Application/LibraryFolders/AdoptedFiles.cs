using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Answers <see cref="IAdoptedFiles"/> from the folders and files on record, and from what is on the disk at
/// that moment. Asked right before a file would be moved or deleted, whatever the caller believes about it: a
/// wrong row somewhere else, or one no scan has corrected yet, must not be enough to lose somebody's film.
/// </summary>
public sealed class AdoptedFiles(
    ImportDbContext dbContext, ILibraryQuery library, IImportFileSystem fileSystem, LandedFiles landed) : IAdoptedFiles
{
    public async Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        var roots = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        foreach (var root in roots.Where(root => FolderOverlap.Contains(root.Path, fullPath)))
        {
            if (root.Kind == LibraryRootKind.Adopted || await IsHandPlacedAsync(root, fullPath, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A file of the managed library that no import put there.</summary>
    private async Task<bool> IsHandPlacedAsync(LibraryRoot root, string fullPath, CancellationToken cancellationToken)
    {
        var key = LibraryFile.KeyOf(root.RelativePathOf(fullPath));
        var file = await dbContext.LibraryFiles.AsNoTracking()
            .FirstOrDefaultAsync(file => file.RootId == root.Id && file.PathKey == key, cancellationToken);
        return file?.Origin == LibraryFileOrigin.Adopted || await TookAnImportsPlaceAsync(file, fullPath, cancellationToken);
    }

    /// <summary>
    /// Whether an import's file was here and another one is now, which the next scan is going to find. A place
    /// no landing is on record for is not this one's to judge, and neither is a file that cannot be read.
    /// </summary>
    private async Task<bool> TookAnImportsPlaceAsync(LibraryFile? file, string fullPath, CancellationToken cancellationToken)
    {
        if (await ReadContentAsync(fullPath, cancellationToken) is not { } fingerprint || file?.Fingerprint == fingerprint)
        {
            return false;
        }

        var held = (await library.FindFilesAsync([fullPath], cancellationToken)).FirstOrDefault();
        Guid[] assets = held is null ? [] : [held.AssetId];
        return await landed.IsLandedAsync(fullPath, assets, held?.WorkId ?? file?.WorkId ?? Guid.Empty, fingerprint, cancellationToken) == false;
    }

    private async Task<string?> ReadContentAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            return fileSystem.FileExists(fullPath) ? await fileSystem.ComputeFingerprintAsync(fullPath, cancellationToken) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
