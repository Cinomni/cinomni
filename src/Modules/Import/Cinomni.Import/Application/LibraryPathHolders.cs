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
        var managed = await dbContext.LibraryRoots.AsNoTracking()
            .FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, cancellationToken);
        if (managed is null || !FolderOverlap.Contains(managed.Path, path))
        {
            return false;
        }

        var key = LibraryFile.KeyOf(Path.GetRelativePath(managed.Path, path).Replace(Path.DirectorySeparatorChar, '/'));
        var file = await dbContext.LibraryFiles.AsNoTracking()
            .FirstOrDefaultAsync(row => row.RootId == managed.Id && row.PathKey == key, cancellationToken);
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
        var landed = await dbContext.Matches.AsNoTracking()
            .Where(match => match.TargetPath == path
                && (match.State == ImportFileMatchState.Operated
                    || match.State == ImportFileMatchState.Probed
                    || match.State == ImportFileMatchState.Registered))
            .Join(dbContext.Jobs, match => match.ImportJobId, job => job.Id, (match, job) => new { match.AssetId, match.UnitIds, job.WorkId, job.CreatedAt })
            .OrderByDescending(landing => landing.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return landed is not null
            && isSomethingElse(landed.WorkId, landed.UnitIds)
            && await StateOfAsync(landed.AssetId, cancellationToken) is null;
    }

    private async Task<MediaAssetState?> StateOfAsync(Guid assetId, CancellationToken cancellationToken) =>
        (await library.FindFilesOfAssetsAsync([assetId], cancellationToken)).FirstOrDefault()?.State;

    private static bool IsLive(MediaAssetState state) => state is MediaAssetState.Active or MediaAssetState.Missing;
}
