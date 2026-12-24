using Cinomni.Import.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Persistence;

/// <summary>
/// Holds what is on record about one file of a library folder still while something that cannot be undone is
/// decided and done about it. A scan, the adoption worker and an administrator's correction all write to that
/// row, so whichever of them comes later waits for the unit of work to end and finds the row as it was left.
/// </summary>
internal static class LibraryFileLock
{
    /// <summary>
    /// Locks the file's row for the rest of the transaction and returns it as it now stands. A path without a
    /// row gets one for as long as the lock lasts, so that nobody can record a file there meanwhile: when
    /// <c>IsOnRecord</c> is false the caller removes it again.
    /// </summary>
    public static async Task<(LibraryFile Row, bool IsOnRecord)> LockFileAsync(
        this ImportDbContext dbContext, Guid rootId, string relativePath, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = LibraryFile.KeyOf(relativePath);
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM import.library_files WHERE root_id = {rootId} AND path_key = {key} FOR UPDATE", cancellationToken);
        if (await dbContext.LibraryFiles.FirstOrDefaultAsync(file => file.RootId == rootId && file.PathKey == key, cancellationToken)
            is { } known)
        {
            await dbContext.Entry(known).ReloadAsync(cancellationToken);
            return (known, true);
        }

        // It says nothing about whose file this is, and must not be taken for a file that somebody placed there.
        var placeholder = LibraryFile.Create(rootId, relativePath, LibraryFileState.Ignored, now);
        placeholder.RecordOrigin(LibraryFileOrigin.Imported);
        dbContext.LibraryFiles.Add(placeholder);
        await dbContext.SaveChangesAsync(cancellationToken);
        return (placeholder, false);
    }
}
