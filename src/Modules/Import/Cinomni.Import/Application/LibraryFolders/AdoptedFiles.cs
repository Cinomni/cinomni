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
/// <para>
/// In the library itself a file is somebody's until an import's own account of its landing says that it is
/// Cinomni's. Nothing on record, a record that does not fit what is there, and a file nobody can read all
/// leave it theirs.
/// </para>
/// </summary>
public sealed class AdoptedFiles(
    ImportDbContext dbContext,
    ILibraryQuery library,
    IImportFileSystem fileSystem,
    LandedFiles landed,
    IManagedLibrary managedLibrary,
    ImportOptions options)
    : IAdoptedFiles
{
    public Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default) =>
        IsSomebodysAsync(fullPath, [], playedUntilNow: null, cancellationToken);

    public Task<bool> IsProtectedAsync(string fullPath, Guid playedUntilNow, CancellationToken cancellationToken = default) =>
        IsSomebodysAsync(fullPath, [], playedUntilNow, cancellationToken);

    public Task<bool> IsProtectedAsync(
        string fullPath, IReadOnlyCollection<Guid> knownAs, CancellationToken cancellationToken = default) =>
        IsSomebodysAsync(fullPath, knownAs, playedUntilNow: null, cancellationToken);

    public async Task<bool> IsLibraryInPlaceAsync(CancellationToken cancellationToken = default) =>
        await managedLibrary.FindProblemAsync(cancellationToken) is null;

    private async Task<bool> IsSomebodysAsync(
        string fullPath, IReadOnlyCollection<Guid> knownAs, Guid? playedUntilNow, CancellationToken cancellationToken)
    {
        var roots = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        var around = roots.Where(root => FolderOverlap.Contains(root.Path, fullPath)).ToList();
        if (around.Exists(root => root.Kind == LibraryRootKind.Adopted))
        {
            return true;
        }

        var managed = around.Find(root => root.Kind == LibraryRootKind.Managed);

        // The configured library may not be on record yet, or no longer be the one that is. Its files are
        // judged all the same.
        return (managed is not null || IsInTheConfiguredLibrary(fullPath))
            && await IsHandPlacedAsync(managed, fullPath, knownAs, playedUntilNow, cancellationToken);
    }

    private bool IsInTheConfiguredLibrary(string fullPath) =>
        !string.IsNullOrWhiteSpace(options.LibraryRoot) && FolderOverlap.Contains(options.LibraryRoot, fullPath);

    /// <summary>
    /// A file of the managed library that no import put there, by its row or by what every import wrote down.
    /// The row of one that is gone protects nothing: somebody took it away, and its place is free again. Nor
    /// does it speak for what an import has landed there since and no scan has met yet.
    /// </summary>
    private async Task<bool> IsHandPlacedAsync(
        LibraryRoot? root, string fullPath, IReadOnlyCollection<Guid> knownAs, Guid? playedUntilNow, CancellationToken cancellationToken)
    {
        var key = root is null ? null : LibraryFile.KeyOf(root.RelativePathOf(fullPath));
        var file = key is null
            ? null
            : await dbContext.LibraryFiles.AsNoTracking()
                .FirstOrDefaultAsync(file => file.RootId == root!.Id && file.PathKey == key, cancellationToken);
        var isOnRecordAsTheirs = file?.Origin == LibraryFileOrigin.Adopted;

        FileContent? content;
        try
        {
            content = await fileSystem.ReadContentAsync(fullPath, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Something is there and nobody can say what.
            return true;
        }

        if (content is null)
        {
            // Nothing is there, unless the disk is not: an empty library is how one looks without its disk.
            return isOnRecordAsTheirs && IsLibraryAway(root!.Path);
        }

        return (isOnRecordAsTheirs && file!.Fingerprint == content.Fingerprint)
            || !await IsLandedAsync(file, fullPath, knownAs, content, playedUntilNow, cancellationToken);
    }

    private bool IsLibraryAway(string root) => !fileSystem.RootAccessible(root) || fileSystem.RootIsEmpty(root);

    /// <summary>
    /// Whether an import landed what is there now, whatever the file's row says: the next scan has yet to find
    /// a file that somebody put in its place, or put back after it was set aside.
    /// </summary>
    private async Task<bool> IsLandedAsync(
        LibraryFile? file,
        string fullPath,
        IReadOnlyCollection<Guid> knownAs,
        FileContent content,
        Guid? playedUntilNow,
        CancellationToken cancellationToken)
    {
        var held = (await library.FindFilesAsync([fullPath], cancellationToken)).FirstOrDefault();
        Guid[] assets = [.. new[] { held?.AssetId, file?.AssetId }.OfType<Guid>().Union(knownAs)];
        return await landed.IsLandedAsync(fullPath, assets, content, playedUntilNow, cancellationToken);
    }
}
