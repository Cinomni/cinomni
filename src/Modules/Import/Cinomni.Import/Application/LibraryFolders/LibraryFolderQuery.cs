using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>A library folder as the console lists it.</summary>
/// <param name="Problem">On the library itself: what keeps the configured one from being written to.</param>
public sealed record LibraryRootOverview(
    LibraryRoot Root, LibraryScan? LastScan, IReadOnlyDictionary<LibraryFileState, int> Counts, Failure? Problem = null);

public sealed record LibraryFilePage(IReadOnlyList<LibraryFile> Items, int Total, int Offset, int Limit);

/// <summary>What the console reads about library folders, their scans and their files.</summary>
public sealed class LibraryFolderQuery(ImportDbContext dbContext, ManagedLibraryStatus library)
{
    public const int MaxPageSize = 200;

    public async Task<IReadOnlyList<LibraryRootOverview>> ListRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = await dbContext.LibraryRoots.AsNoTracking().OrderBy(root => root.CreatedAt).ToListAsync(cancellationToken);
        var latest = await dbContext.LibraryScans.AsNoTracking()
            .Where(scan => !dbContext.LibraryScans.Any(other => other.RootId == scan.RootId && other.CreatedAt > scan.CreatedAt))
            .ToListAsync(cancellationToken);
        var counts = await dbContext.LibraryFiles.AsNoTracking()
            .GroupBy(file => new { file.RootId, file.State })
            .Select(group => new { group.Key.RootId, group.Key.State, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return
        [
            .. roots.Select(root => new LibraryRootOverview(
                root,
                latest.FirstOrDefault(scan => scan.RootId == root.Id),
                counts.Where(count => count.RootId == root.Id).ToDictionary(count => count.State, count => count.Count),
                root.Kind == LibraryRootKind.Managed ? library.Problem?.Why : null)),
        ];
    }

    public async Task<LibraryRootOverview?> GetRootAsync(Guid id, CancellationToken cancellationToken = default) =>
        (await ListRootsAsync(cancellationToken)).FirstOrDefault(root => root.Root.Id == id);

    /// <summary>The scans of a folder, newest first. Old ones are deleted, so there are never many.</summary>
    public async Task<IReadOnlyList<LibraryScan>> ListScansAsync(Guid rootId, CancellationToken cancellationToken = default) =>
        await dbContext.LibraryScans.AsNoTracking()
            .Where(scan => scan.RootId == rootId)
            .OrderByDescending(scan => scan.CreatedAt)
            .ToListAsync(cancellationToken);

    public Task<LibraryScan?> GetScanAsync(Guid id, CancellationToken cancellationToken = default) =>
        dbContext.LibraryScans.AsNoTracking().FirstOrDefaultAsync(scan => scan.Id == id, cancellationToken);

    /// <summary>What a scan left out, by reason. Empty for one that left nothing out, and for one that ran before names were kept.</summary>
    public async Task<IReadOnlyList<LibraryScanSkip>> ListSkippedAsync(Guid scanId, CancellationToken cancellationToken = default) =>
        [.. (await dbContext.LibraryScanSkips.AsNoTracking().Where(skip => skip.ScanId == scanId).ToListAsync(cancellationToken))
            .OrderBy(skip => skip.Reason)];

    /// <param name="text">Part of the path or of the title, whatever its case.</param>
    public async Task<LibraryFilePage> PageFilesAsync(
        Guid? rootId,
        IReadOnlyCollection<LibraryFileState> states,
        string? text,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, MaxPageSize);
        var query = dbContext.LibraryFiles.AsNoTracking();
        if (rootId is { } root)
        {
            query = query.Where(file => file.RootId == root);
        }

        if (states.Count > 0)
        {
            query = query.Where(file => states.Contains(file.State));
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            // What somebody types is text to look for, so its own % and _ are not wildcards.
            var pattern = $"%{text.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";
            query = query.Where(file => EF.Functions.ILike(file.RelativePath, pattern, @"\")
                || (file.MatchTitle != null && EF.Functions.ILike(file.MatchTitle, pattern, @"\")));
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderBy(file => file.RelativePath)
            .ThenBy(file => file.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return new LibraryFilePage(items, total, offset, limit);
    }

    /// <summary>Where the files an extra copy points at are: their path, and the folder that path is relative to.</summary>
    public async Task<IReadOnlyDictionary<Guid, LibraryFileLocation>> PathsOfAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken = default) =>
        fileIds.Count == 0
            ? new Dictionary<Guid, LibraryFileLocation>()
            : await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => fileIds.Contains(file.Id))
                .Join(dbContext.LibraryRoots, file => file.RootId, root => root.Id,
                    (file, root) => new { file.Id, file.RelativePath, RootId = root.Id, RootName = root.Name })
                .ToDictionaryAsync(row => row.Id, row => new LibraryFileLocation(row.RelativePath, row.RootId, row.RootName), cancellationToken);
}

/// <summary>A file named by path, with the folder the path belongs to.</summary>
public sealed record LibraryFileLocation(string RelativePath, Guid RootId, string RootName);
