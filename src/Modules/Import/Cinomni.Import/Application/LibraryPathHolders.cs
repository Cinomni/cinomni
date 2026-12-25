using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application;

/// <summary>
/// Finds out what a library path is already used for. The name of a file says what it was imported as; an
/// administrator can have said since that it is another episode, or another title. Whatever plays from it now
/// must not lose it to a download of what the name says.
/// </summary>
public sealed class LibraryPathHolders(ImportDbContext dbContext, ILibraryQuery library, IImportFileSystem fileSystem)
{
    /// <summary>
    /// Whether the file at <paramref name="path"/> serves something that a file for <paramref name="unitIds"/>
    /// does not, and so must not be replaced by it. A file that is missing counts: the library waits for it
    /// at that path. So does one that another file has replaced in part and that is still the only one with
    /// the rest of what it holds. One that serves no unit on record, from before units were recorded, does not.
    /// </summary>
    public async Task<bool> IsHeldForSomethingElseAsync(
        string path, Guid workId, IReadOnlyCollection<Guid> unitIds, CancellationToken cancellationToken = default)
    {
        // A film is its own unit. An episode's id is never a work id, so this changes nothing for a series.
        var arriving = unitIds.Append(workId).ToHashSet();

        var tracked = (await library.FindFilesAsync([path], cancellationToken)).FirstOrDefault();
        var isHeld = tracked switch
        {
            null => false,
            { IsCurrent: true } when IsLive(tracked.State) => IsSomethingElse(tracked.WorkId, tracked.UnitIds),
            _ => await IsStillNeededAsync(path, [.. tracked.UnitIds.Where(unit => !arriving.Contains(unit))], cancellationToken),
        };
        if (isHeld)
        {
            return true;
        }

        return await IsIdentifiedAsSomethingElseAsync(path, IsSomethingElse, cancellationToken)
            || await HasJustLandedAsSomethingElseAsync(path, IsSomethingElse, cancellationToken);

        bool IsSomethingElse(Guid? holderWorkId, IReadOnlyCollection<Guid> holderUnitIds) =>
            holderWorkId != workId || !holderUnitIds.All(arriving.Contains);
    }

    /// <summary>
    /// Whether every one of <paramref name="unitIds"/> is played from another file than the one at
    /// <paramref name="path"/>, and that file is on the disk at this moment. Whatever anybody has on record
    /// about the file at the path, it is not to be set aside while this says no.
    /// </summary>
    public async Task<bool> ArePlayedElsewhereAsync(
        string path, IReadOnlyList<Guid> unitIds, CancellationToken cancellationToken = default)
    {
        var playing = (await library.GetByUnitsAsync(unitIds, cancellationToken))
            .Where(asset => asset.State == MediaAssetState.Active)
            .Select(asset => asset.Id.Value)
            .ToList();
        var played = new HashSet<Guid>();
        foreach (var other in await library.FindFilesOfAssetsAsync(playing, cancellationToken))
        {
            if (fileSystem.FileExists(other.FullPath)
                && !await fileSystem.HasSameContentAsync(path, other.FullPath, cancellationToken))
            {
                played.UnionWith(other.UnitIds);
            }
        }

        return unitIds.All(played.Contains);
    }

    /// <summary>Whether the file at the path is the only one with any of the units. Unread, it is taken for one.</summary>
    private async Task<bool> IsStillNeededAsync(string path, IReadOnlyList<Guid> unitIds, CancellationToken cancellationToken)
    {
        if (unitIds.Count == 0 || !fileSystem.FileExists(path))
        {
            return false;
        }

        try
        {
            return !await ArePlayedElsewhereAsync(path, unitIds, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// What the scans of the library know about the file, for as long as Library has not heard of it: what an
    /// administrator says it is takes a while to get there, and longer when a provider does not answer. A file
    /// that was left out, or of which somebody said what it is, stays where it is under the name it has.
    /// </summary>
    private async Task<bool> IsIdentifiedAsSomethingElseAsync(
        string path, Func<Guid?, IReadOnlyCollection<Guid>, bool> isSomethingElse, CancellationToken cancellationToken)
    {
        var file = await FindScannedAsync(path, cancellationToken);
        return file?.State switch
        {
            LibraryFileState.Adopting => true,
            LibraryFileState.Matched or LibraryFileState.NeedsReview => file.MatchLocked,
            LibraryFileState.Duplicate or LibraryFileState.Failed => file.MatchLocked && fileSystem.FileExists(path),
            LibraryFileState.Ignored => fileSystem.FileExists(path),
            LibraryFileState.Registered => isSomethingElse(file.WorkId, file.UnitIds)
                && await StateOfAsync(file.AssetId, cancellationToken) is not (MediaAssetState.Upgraded or MediaAssetState.Removed),
            _ => false,
        };
    }

    /// <summary>What the last import to land there recorded, until Library has registered it.</summary>
    private async Task<bool> HasJustLandedAsSomethingElseAsync(
        string path, Func<Guid?, IReadOnlyCollection<Guid>, bool> isSomethingElse, CancellationToken cancellationToken)
    {
        var landed = await LandedAt(path)
            .Join(dbContext.Jobs, match => match.ImportJobId, job => job.Id, (match, job) => new { match.AssetId, match.UnitIds, job.WorkId, job.CreatedAt })
            .OrderByDescending(landing => landing.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return landed is not null
            && isSomethingElse(landed.WorkId, landed.UnitIds)
            && await StateOfAsync(landed.AssetId, cancellationToken) is null;
    }

    /// <summary>
    /// Whether anybody has a use for the file at <paramref name="path"/> besides
    /// <paramref name="replacedAssetId"/>, the asset that played it until another file took over: another
    /// asset that plays it, somebody who said what it is or left it out, or an import that has landed there
    /// and that Library has not registered yet.
    /// </summary>
    public async Task<bool> IsHeldByAnybodyElseAsync(
        string path, Guid replacedAssetId, CancellationToken cancellationToken = default)
    {
        if ((await library.FindFilesAsync([path], cancellationToken))
            .Any(file => file.AssetId != replacedAssetId && file.IsCurrent && IsLive(file.State)))
        {
            return true;
        }

        if (await FindScannedAsync(path, cancellationToken) is { } scanned && !IsWhatItLeft(scanned, replacedAssetId))
        {
            return true;
        }

        var landed = await LandedAt(path).Select(match => match.AssetId).Distinct().ToListAsync(cancellationToken);
        return (await library.FindFilesOfAssetsAsync(landed, cancellationToken)).Count < landed.Count;
    }

    /// <summary>
    /// Whether nobody has decided anything about the file since that asset played it. What a scan by itself
    /// thinks of a file the library no longer plays is only a proposal, and it changes with what else there
    /// is. It has an asset of its own by then, which nothing is played as.
    /// </summary>
    private static bool IsWhatItLeft(LibraryFile file, Guid replacedAssetId) =>
        file.State switch
        {
            LibraryFileState.Registered => file.AssetId == replacedAssetId,
            LibraryFileState.Duplicate or LibraryFileState.NeedsReview or LibraryFileState.Matched => !file.MatchLocked,
            _ => false,
        };

    /// <summary>What the scans have on record about a path of Cinomni's own library.</summary>
    private async Task<LibraryFile?> FindScannedAsync(string path, CancellationToken cancellationToken)
    {
        var managed = await dbContext.LibraryRoots.AsNoTracking()
            .FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, cancellationToken);
        if (managed is null || !FolderOverlap.Contains(managed.Path, path))
        {
            return null;
        }

        var key = LibraryFile.KeyOf(Path.GetRelativePath(managed.Path, path).Replace(Path.DirectorySeparatorChar, '/'));
        return await dbContext.LibraryFiles.AsNoTracking()
            .FirstOrDefaultAsync(row => row.RootId == managed.Id && row.PathKey == key, cancellationToken);
    }

    private IQueryable<ImportFileMatch> LandedAt(string path) =>
        dbContext.Matches.AsNoTracking()
            .Where(match => match.TargetPath == path
                && (match.State == ImportFileMatchState.Operated
                    || match.State == ImportFileMatchState.Probed
                    || match.State == ImportFileMatchState.Registered));

    private async Task<MediaAssetState?> StateOfAsync(Guid assetId, CancellationToken cancellationToken) =>
        (await library.FindFilesOfAssetsAsync([assetId], cancellationToken)).FirstOrDefault()?.State;

    private static bool IsLive(MediaAssetState state) => state is MediaAssetState.Active or MediaAssetState.Missing;
}
