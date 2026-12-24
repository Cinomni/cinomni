using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application;

/// <summary>Read model over the import jobs and their file-operation/history trail.</summary>
public sealed class ImportJobQuery(ImportDbContext dbContext) : IImportQuery
{
    public async Task<IReadOnlyList<ImportJobSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        // The file count is a projected scalar on purpose: Include(Matches) here would turn the
        // job list into a cartesian product for every season pack in the history.
        var jobs = await dbContext.Jobs
            .AsNoTracking()
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => new
            {
                Job = j,
                FileCount = j.Matches.Count,
                OpenFiles = j.Matches.Count(m => !ImportFileMatch.SettledStates.Contains(m.State)),
            })
            .ToListAsync(cancellationToken);
        return jobs.Select(j => ToSummary(j.Job, j.FileCount, j.OpenFiles)).ToList();
    }

    public async Task<ImportJobDetail?> GetAsync(ImportJobId jobId, CancellationToken cancellationToken = default)
    {
        var job = await dbContext.Jobs
            .AsNoTracking()
            .Include(j => j.Matches)
            .Include(j => j.Operations)
            .Include(j => j.History)
            .FirstOrDefaultAsync(j => j.Id == jobId.Value, cancellationToken);
        if (job is null)
        {
            return null;
        }

        var matches = job.Matches
            .OrderBy(m => m.Seq)
            .Select(m => new ImportFileMatchSummary(
                m.Seq,
                m.SourcePath,
                m.Size,
                m.TargetPath,
                m.AssetId,
                m.UnitIds,
                m.SeasonNumber,
                m.EpisodeNumbers,
                m.State,
                m.Reason,
                m.ReasonCode,
                m.DuplicateOfAssetId))
            .ToList();

        var operations = job.Operations
            .OrderBy(o => o.Seq)
            .Select(o => new FileOperationSummary(o.Seq, o.Type, o.FromPath, o.ToPath, o.State, o.Verified))
            .ToList();

        var history = job.History
            .OrderBy(h => h.Seq)
            .Select(h => new ImportHistoryEntry(h.Seq, h.FromState, h.ToState, h.Trigger, h.OccurredAt, h.Note))
            .ToList();

        var summary = ToSummary(job, matches.Count, job.Matches.Count(m => !m.IsSettled));
        return new ImportJobDetail(summary, job.MediaInfo, operations, history, matches);
    }

    public async Task<IReadOnlyList<DownloadImport>> FindByDownloadsAsync(
        IReadOnlyCollection<Guid> downloadTaskIds, CancellationToken cancellationToken = default)
    {
        if (downloadTaskIds.Count == 0)
        {
            return [];
        }

        var jobs = await dbContext.Jobs
            .AsNoTracking()
            .Where(j => downloadTaskIds.Contains(j.DownloadTaskId))
            .Select(j => new { j.Id, j.DownloadTaskId, j.State, j.AssetId, j.Reason, j.ReasonCode, j.FailureClass })
            .ToListAsync(cancellationToken);

        return jobs
            .Select(j => j.State switch
            {
                ImportJobState.Registered =>
                    new DownloadImport(j.DownloadTaskId, j.Id, DownloadImportStatus.Completed, j.AssetId),
                ImportJobState.Rejected or ImportJobState.Unmatched =>
                    new DownloadImport(
                        j.DownloadTaskId, j.Id, DownloadImportStatus.Failed, null,
                        new Failure(
                            j.Reason ?? "The import ended without landing anything.",
                            j.FailureClass ?? FailureClass.Release,
                            j.ReasonCode)),
                _ => new DownloadImport(j.DownloadTaskId, j.Id, DownloadImportStatus.Working, null),
            })
            .ToList();
    }

    private static ImportJobSummary ToSummary(ImportJob job, int fileCount, int openFiles) => new(
        new ImportJobId(job.Id),
        job.DownloadTaskId,
        job.IntentId,
        job.State,
        job.SourcePath,
        job.TargetPath,
        job.AssetId,
        job.Reason,
        fileCount,
        job.LastFailure,
        job.WaitingSince,
        job.IsWaiting ? job.NextAttemptAt : null,
        job.Deferrals,
        job.AttemptId,
        job.WorkId,
        job.CreatedAt,
        job.UpdatedAt,
        ActionsFor(job, openFiles));

    private static IReadOnlyList<ImportAction> ActionsFor(ImportJob job, int openFiles)
    {
        var actions = new List<ImportAction>(3);
        if (job.CanRetry)
        {
            actions.Add(ImportAction.Retry);
        }

        if (openFiles > 0 && job.TakesRematch)
        {
            actions.Add(ImportAction.Rematch);
        }

        if (job.CanDiscard)
        {
            actions.Add(ImportAction.Discard);
        }

        return actions;
    }
}
