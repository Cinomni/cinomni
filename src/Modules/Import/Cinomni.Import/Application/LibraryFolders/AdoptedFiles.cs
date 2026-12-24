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
    ImportDbContext dbContext, ILibraryQuery library, IImportFileSystem fileSystem, ILibraryFileReader reader, LandedFiles landed)
    : IAdoptedFiles
{
    public Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default) =>
        IsSomebodysAsync(fullPath, playedUntilNow: null, cancellationToken);

    public Task<bool> IsProtectedAsync(string fullPath, Guid playedUntilNow, CancellationToken cancellationToken = default) =>
        IsSomebodysAsync(fullPath, playedUntilNow, cancellationToken);

    private async Task<bool> IsSomebodysAsync(string fullPath, Guid? playedUntilNow, CancellationToken cancellationToken)
    {
        var roots = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        foreach (var root in roots.Where(root => FolderOverlap.Contains(root.Path, fullPath)))
        {
            if (root.Kind == LibraryRootKind.Adopted || await IsHandPlacedAsync(root, fullPath, playedUntilNow, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A file of the managed library that no import put there, by its row or by what every import wrote down.
    /// The row of one that is gone protects nothing: somebody took it away, and its place is free again. Nor
    /// does it speak for what an import has landed there since and no scan has met yet.
    /// </summary>
    private async Task<bool> IsHandPlacedAsync(
        LibraryRoot root, string fullPath, Guid? playedUntilNow, CancellationToken cancellationToken)
    {
        var key = LibraryFile.KeyOf(root.RelativePathOf(fullPath));
        var file = await dbContext.LibraryFiles.AsNoTracking()
            .FirstOrDefaultAsync(file => file.RootId == root.Id && file.PathKey == key, cancellationToken);
        var isOnRecordAsTheirs = file?.Origin == LibraryFileOrigin.Adopted;
        if (isOnRecordAsTheirs && IsGone(root, fullPath))
        {
            return false;
        }

        if (await ReadContentAsync(fullPath, cancellationToken) is not { } fingerprint
            || (isOnRecordAsTheirs && file!.Fingerprint == fingerprint))
        {
            return isOnRecordAsTheirs;
        }

        var isLanded = await IsLandedAsync(file, fullPath, fingerprint, playedUntilNow, cancellationToken);
        return isOnRecordAsTheirs ? isLanded != true : isLanded == false;
    }

    /// <summary>
    /// Whether nothing is there, as opposed to a disk that is not: an empty library is how one looks while it
    /// is not mounted.
    /// </summary>
    private bool IsGone(LibraryRoot root, string fullPath) =>
        reader.LookAtFile(fullPath).Status == LibraryFileStatus.Gone
        && fileSystem.RootAccessible(root.Path)
        && !fileSystem.RootIsEmpty(root.Path);

    /// <summary>
    /// Whether an import landed what is there now, whatever the file's row says: the next scan has yet to find
    /// a file that somebody put in its place, or put back after it was set aside. Null where no landing is on
    /// record, which is not this one's to judge.
    /// </summary>
    private async Task<bool?> IsLandedAsync(
        LibraryFile? file, string fullPath, string fingerprint, Guid? playedUntilNow, CancellationToken cancellationToken)
    {
        var held = (await library.FindFilesAsync([fullPath], cancellationToken)).FirstOrDefault();
        Guid[] assets = [.. new[] { held?.AssetId, file?.AssetId }.OfType<Guid>().Distinct()];
        return await landed.IsLandedAsync(
            fullPath, assets, held?.WorkId ?? file?.WorkId ?? Guid.Empty, fingerprint, playedUntilNow, cancellationToken);
    }

    /// <summary>The fingerprint of what is there; null when nothing is, or it cannot be read.</summary>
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
