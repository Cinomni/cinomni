using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Backup;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Answers <see cref="IAdoptedFiles"/> from the folders and files on record. Asked right before a file
/// would be moved or deleted, whatever the caller believes about it: a wrong row somewhere else must not
/// be enough to lose somebody's film.
/// </summary>
public sealed class AdoptedFiles(ImportDbContext dbContext) : IAdoptedFiles
{
    public async Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        var roots = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        var real = PathGuard.RealPath(Path.GetFullPath(fullPath)) ?? fullPath;
        foreach (var root in roots)
        {
            var inside = BackupRoot.Contains(root.Path, fullPath)
                || BackupRoot.Contains(PathGuard.RealPath(root.Path) ?? root.Path, real);
            if (inside && root.Kind == LibraryRootKind.Adopted)
            {
                return true;
            }

            if (inside && await IsHandPlacedAsync(root, fullPath, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A file of the managed library that no import put there.</summary>
    private async Task<bool> IsHandPlacedAsync(LibraryRoot root, string fullPath, CancellationToken cancellationToken)
    {
        var relative = Path.GetRelativePath(root.Path, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        var key = LibraryFile.KeyOf(relative);
        return await dbContext.LibraryFiles.AsNoTracking()
            .AnyAsync(file => file.RootId == root.Id && file.PathKey == key && file.Origin == LibraryFileOrigin.Adopted, cancellationToken);
    }
}
