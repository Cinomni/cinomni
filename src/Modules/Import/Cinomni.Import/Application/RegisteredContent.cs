using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>An asset that already holds the content of a downloaded file.</summary>
public sealed record RegisteredTwin(Guid AssetId, string Path);

/// <summary>
/// Finds out whether the content of a downloaded file is already in the library for the same title — landed
/// by another import, or a file somebody already had. Importing it again would register one film twice and
/// set aside a perfectly good copy to put the same bytes in its place.
/// </summary>
public sealed class RegisteredContent(
    ImportDbContext dbContext,
    ILibraryQuery library,
    IImportFileSystem fileSystem,
    ILogger<RegisteredContent> logger)
{
    /// <summary>How many files with the same fingerprint are compared before giving up. More than one is already odd.</summary>
    private const int MaxCandidates = 5;

    private sealed record Candidate(Guid AssetId, string Path, IReadOnlyList<Guid> UnitIds);

    /// <summary>The asset that already holds what <paramref name="match"/> would register, or null.</summary>
    public async Task<RegisteredTwin?> FindAsync(
        ImportJob job, ImportFileMatch match, CancellationToken cancellationToken = default)
    {
        if (job.WorkId == Guid.Empty || string.IsNullOrEmpty(match.Hash))
        {
            return null;
        }

        var candidates = await LandedByOtherImportsAsync(job, match, cancellationToken);
        candidates.AddRange(await AdoptedAsync(job, match, cancellationToken));

        foreach (var candidate in candidates.Where(c => match.UnitIds.All(c.UnitIds.Contains)))
        {
            if (await WhereItPlaysFromAsync(candidate, cancellationToken) is { } path
                && await HoldsTheSameAsync(match.SourcePath, path, cancellationToken))
            {
                logger.LogInformation(
                    "Import job {JobId} found a file of its download already in the library as asset {AssetId}.",
                    job.Id,
                    candidate.AssetId);
                return new RegisteredTwin(candidate.AssetId, path);
            }
        }

        return null;
    }

    private async Task<List<Candidate>> LandedByOtherImportsAsync(
        ImportJob job, ImportFileMatch match, CancellationToken cancellationToken) =>
        await dbContext.Matches
            .AsNoTracking()
            .Where(m => m.Hash == match.Hash
                && m.Size == match.Size
                && m.State == ImportFileMatchState.Registered
                && m.TargetPath != null
                && m.ImportJobId != job.Id)
            .Join(
                dbContext.Jobs.Where(j => j.WorkId == job.WorkId),
                m => m.ImportJobId,
                j => j.Id,
                (m, j) => new { Match = m, j.CreatedAt })
            .OrderByDescending(x => x.CreatedAt)
            .Take(MaxCandidates)
            .Select(x => new Candidate(x.Match.AssetId, x.Match.TargetPath!, x.Match.UnitIds))
            .ToListAsync(cancellationToken);

    private async Task<List<Candidate>> AdoptedAsync(
        ImportJob job, ImportFileMatch match, CancellationToken cancellationToken)
    {
        var files = await dbContext.LibraryFiles
            .AsNoTracking()
            .Where(f => f.Fingerprint == match.Hash
                && f.Size == match.Size
                && f.State == LibraryFileState.Registered
                && f.WorkId == job.WorkId)
            .Join(dbContext.LibraryRoots, f => f.RootId, r => r.Id, (f, r) => new { File = f, Root = r })
            .Take(MaxCandidates)
            .ToListAsync(cancellationToken);
        return [.. files.Select(x => new Candidate(x.File.AssetId, x.Root.FullPathOf(x.File.RelativePath), x.File.UnitIds))];
    }

    /// <summary>
    /// Where the asset's file is now, or null when the library no longer plays it. Library is asked because a
    /// file can have been renamed since, and an asset retired or missing; one it has not heard of yet was
    /// landed a moment ago and is where this module put it.
    /// <para>
    /// One whose file a scan has reported gone does not play it either, even before Library has heard. What is in
    /// that place now is then this very download, put there by an attempt that was cut short before it was
    /// written down: taking it for the lost file would tell nobody that the title has one again.
    /// </para>
    /// </summary>
    private async Task<string?> WhereItPlaysFromAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        var tracked = (await library.FindFilesOfAssetsAsync([candidate.AssetId], cancellationToken)).FirstOrDefault();
        return tracked switch
        {
            null => candidate.Path,
            { State: MediaAssetState.Active } when !await IsReportedGoneAsync(tracked, cancellationToken) => tracked.FullPath,
            _ => null,
        };
    }

    /// <summary>Whether a scan found the asset's file gone and Library has not applied that yet.</summary>
    private Task<bool> IsReportedGoneAsync(TrackedMediaFile tracked, CancellationToken cancellationToken) =>
        dbContext.LibraryFiles.AsNoTracking().AnyAsync(
            file => file.AssetId == tracked.AssetId
                && file.State == LibraryFileState.Missing
                && file.AssetRevision > tracked.FileRevision,
            cancellationToken);

    /// <summary>
    /// A matching fingerprint only says where to look: it covers part of a large file. The files are compared
    /// whole before one is taken for the other.
    /// </summary>
    private async Task<bool> HoldsTheSameAsync(string staged, string registered, CancellationToken cancellationToken)
    {
        try
        {
            return fileSystem.FileExists(registered)
                && await fileSystem.HasSameContentAsync(staged, registered, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A file of the library could not be compared with a downloaded one; they are taken as different.");
            return false;
        }
    }
}
