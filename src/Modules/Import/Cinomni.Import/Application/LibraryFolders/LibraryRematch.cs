using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Identifies again the files an administrator asked about, without scanning their whole folder. Runs on
/// the scan worker, between scans, because it may have to wait for a provider.
/// </summary>
public sealed class LibraryRematch(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryMatcher matcher,
    LibraryIdentification identification,
    LibraryFileInspector inspector,
    ILibraryFileReader reader,
    LibraryFolderOptions options,
    TimeProvider clock)
{
    /// <summary>False when nobody asked for anything.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        dbContext.ChangeTracker.Clear();
        var next = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.State == LibraryFileState.NeedsReview && file.Reason == LibraryReasons.MatchRequested)
            .Where(file => !dbContext.LibraryRoots.Any(root => root.Id == file.RootId && root.RemovalRequestedAt != null))
            .Select(file => (Guid?)file.RootId)
            .FirstOrDefaultAsync(cancellationToken);
        if (next is not { } rootId)
        {
            return false;
        }

        var root = await dbContext.LibraryRoots.AsNoTracking().FirstAsync(candidate => candidate.Id == rootId, cancellationToken);
        var session = await matcher.OpenAsync(rootId, cancellationToken);
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            var files = await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.RootId == rootId && file.State == LibraryFileState.NeedsReview && file.Reason == LibraryReasons.MatchRequested)
                .OrderBy(file => file.PathKey)
                .Take(options.BatchSize)
                .ToListAsync(cancellationToken);
            var findings = new List<LibraryFinding>(files.Count);
            foreach (var file in files)
            {
                findings.Add(await LookAsync(root, file, cancellationToken));
            }

            await identification.IdentifyAsync(
                root, session, findings.Where(finding => finding.Kind == FindingKind.Unidentified), cancellationToken);
            try
            {
                await unitOfWork.ExecuteAsync(token => SaveAsync(session, findings, token), cancellationToken);
                dbContext.ChangeTracker.Clear();
                return true;
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // A scan got to one of them first.
            }
        }
    }

    private async Task<LibraryFinding> LookAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken)
    {
        var path = root.FullPathOf(file.RelativePath);
        var sight = reader.LookAtFile(path);
        var isAsScanned = sight.Status == LibraryFileStatus.Present && sight.Size == file.Size && sight.ModifiedAt == file.ModifiedAt;
        var entry = new LibraryEntry(LibraryEntryKind.File, file.RelativePath, file.Size, file.ModifiedAt, file.Identity);
        var finding = new LibraryFinding(entry, path, isAsScanned ? FindingKind.Unidentified : FindingKind.Changed, file);
        if (isAsScanned && file.MediaInfoJson is null)
        {
            finding.Inspection = await inspector.AnalyseAsync(path, file.Fingerprint, cancellationToken);
        }

        identification.ReadName(finding);
        return finding;
    }

    private async Task SaveAsync(LibraryMatchSession session, List<LibraryFinding> findings, CancellationToken cancellationToken)
    {
        foreach (var finding in findings)
        {
            var row = finding.Row!;
            var file = dbContext.LibraryFiles.Local.FindEntry(row.Id)?.Entity ?? dbContext.LibraryFiles.Attach(row).Entity;
            if (file.Version != row.Version)
            {
                throw new DbUpdateConcurrencyException("A library file changed while it was being identified.");
            }

            if (finding.Kind == FindingKind.Changed)
            {
                file.MarkNeedsReview(LibraryReasons.FileChanged, "It is not as it was when it was scanned. Scan the folder to read it again.");
            }
            else
            {
                if (finding.Inspection?.Media is { } media)
                {
                    file.Observe(row.Size, row.ModifiedAt, row.Fingerprint, row.Identity, clock.GetUtcNow());
                    file.RecordMedia(media);
                }

                await identification.SettleAsync(session, file, finding, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}
