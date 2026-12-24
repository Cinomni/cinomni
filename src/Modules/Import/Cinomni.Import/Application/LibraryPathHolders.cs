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
public sealed class LibraryPathHolders(ImportDbContext dbContext, ILibraryQuery library)
{
    /// <summary>
    /// Whether the file at <paramref name="path"/> serves something that a file for <paramref name="unitIds"/>
    /// does not, and so must not be replaced by it. A file that is missing counts: the library waits for it
    /// at that path. One that serves no unit on record, from before units were recorded, does not.
    /// </summary>
    public async Task<bool> IsHeldForSomethingElseAsync(
        string path, Guid workId, IReadOnlyCollection<Guid> unitIds, CancellationToken cancellationToken = default)
    {
        // A film is its own unit. An episode's id is never a work id, so this changes nothing for a series.
        var arriving = unitIds.Append(workId).ToHashSet();

        var tracked = (await library.FindFilesAsync([path], cancellationToken))
            .FirstOrDefault(file => file.IsCurrent && IsLive(file.State));
        if (tracked is not null && IsSomethingElse(tracked.WorkId, tracked.UnitIds))
        {
            return true;
        }

        return await IsIdentifiedAsSomethingElseAsync(path, IsSomethingElse, cancellationToken)
            || await HasJustLandedAsSomethingElseAsync(path, IsSomethingElse, cancellationToken);

        bool IsSomethingElse(Guid? holderWorkId, IReadOnlyCollection<Guid> holderUnitIds) =>
            holderWorkId != workId || !holderUnitIds.All(arriving.Contains);
    }

    /// <summary>
    /// What the scans of the library know about the file, for as long as Library has not heard of it: what an
    /// administrator says it is takes a while to get there, and longer when a provider does not answer.
    /// </summary>
    private async Task<bool> IsIdentifiedAsSomethingElseAsync(
        string path, Func<Guid?, IReadOnlyCollection<Guid>, bool> isSomethingElse, CancellationToken cancellationToken)
    {
        var file = await FindScannedAsync(path, cancellationToken);
        return file?.State switch
        {
            LibraryFileState.Adopting => true,
            LibraryFileState.Matched or LibraryFileState.NeedsReview => file.MatchLocked,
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
    /// Whether the scans know the file as that asset's, and nobody has decided anything about it since. What
    /// a scan by itself thinks of a file the library no longer plays is only a proposal, and it changes with
    /// what else there is.
    /// </summary>
    private static bool IsWhatItLeft(LibraryFile file, Guid replacedAssetId) =>
        file.AssetId == replacedAssetId && file.State switch
        {
            LibraryFileState.Registered => true,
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
