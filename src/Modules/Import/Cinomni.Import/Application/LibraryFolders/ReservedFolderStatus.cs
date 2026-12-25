using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Folder">A folder Cinomni writes in and cleans up.</param>
/// <param name="AdoptedName">The library folder it is, lies in or holds.</param>
/// <param name="Since">When this process noticed.</param>
public sealed record ReservedFolderConflict(ReservedFolder Folder, string AdoptedName, DateTimeOffset Since);

/// <summary>
/// The last comparison of the folders Cinomni writes in with those it has adopted. Adopting refuses such a
/// folder; this is for the configuration that puts one there afterwards. Kept in memory because whoever is
/// about to write asks every time, and must not wait for a disk.
/// </summary>
public sealed class ReservedFolderStatus
{
    private volatile IReadOnlyList<ReservedFolderConflict> _conflicts = [];

    public IReadOnlyList<ReservedFolderConflict> Conflicts => _conflicts;

    /// <summary>What <paramref name="path"/> shares its place with, or null when nothing.</summary>
    public ReservedFolderConflict? Find(string path) =>
        _conflicts.FirstOrDefault(conflict => string.Equals(conflict.Folder.Path, path, PathGuard.Comparison));

    internal void Report(IReadOnlyList<ReservedFolderConflict> conflicts) => _conflicts = conflicts;
}

/// <summary>Makes that comparison: at the start, before anything is written, and every minute from then on.</summary>
public sealed class ReservedFolderCheck(
    ImportDbContext dbContext,
    IReservedFolders reserved,
    ReservedFolderStatus status,
    TimeProvider clock,
    ILogger<ReservedFolderCheck> logger)
{
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        List<AdoptedFolder> adopted;
        try
        {
            adopted = await dbContext.LibraryRoots.AsNoTracking()
                .Where(root => root.Kind == LibraryRootKind.Adopted)
                .OrderBy(root => root.Name)
                .Select(root => new AdoptedFolder(root.Name, root.Path))
                .ToListAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.InvalidCatalogName)
        {
            // Nothing is migrated yet. The start asks again once it is.
            return;
        }

        var now = clock.GetUtcNow();
        var conflicts = new List<ReservedFolderConflict>();
        foreach (var folder in adopted.Count == 0 ? [] : reserved.List())
        {
            if (adopted.Find(root => FolderOverlap.Between(root.Path, folder.Path)) is not { } around)
            {
                continue;
            }

            var known = status.Find(folder.Path);
            if (known?.AdoptedName != around.Name)
            {
                logger.LogError(
                    "Nothing is written to the folder for {Purpose}: it is, holds or lies inside the library folder {Folder}, where Cinomni never writes. "
                    + "Give it a folder of its own in the server's configuration and restart, or remove the library folder.",
                    folder.Purpose,
                    around.Name);
                known = new ReservedFolderConflict(folder, around.Name, now);
            }

            conflicts.Add(known);
        }

        status.Report(conflicts);
    }

    /// <summary>
    /// Only what is compared. The start of a new version asks before it migrates, and columns it is about to
    /// add must not keep it from seeing the folders.
    /// </summary>
    private sealed record AdoptedFolder(string Name, string Path);
}
