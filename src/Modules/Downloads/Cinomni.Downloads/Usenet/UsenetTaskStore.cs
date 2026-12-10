using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Diagnostics;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Diagnostics;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// How a Usenet download's outcome is written: the task row, its new history lines and the events the
/// acquisition is waiting for, committed together. Shared by the tick that fetches and the worker that
/// finishes a download, so both settle a task the same way.
/// </summary>
public sealed class UsenetTaskStore(
    DownloadsDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    ILogger<UsenetTaskStore> logger)
{
    public Task<DownloadTask?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Tasks
            .Include(t => t.History)
            .Include(t => t.Claims)
            .Include(t => t.Files)
            .Include(t => t.Units)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public async Task PersistAsync(DownloadTask task, int historyBefore, IReadOnlyList<IDomainEvent> events, CancellationToken cancellationToken)
    {
        var newHistory = task.History.Skip(historyBefore).ToList();
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.History.AddRange(newHistory);
            await dbContext.SaveChangesAsync(token);
            foreach (var domainEvent in events)
            {
                await eventBus.PublishAsync(domainEvent, token);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Fails the download with a reason the operator reads, and frees its folder of everything but the
    /// NZB: an Error task is never advanced again, so what was fetched is not coming back.
    /// </summary>
    public async Task FailAsync(DownloadTask task, int historyBefore, string reason, CancellationToken cancellationToken)
    {
        if (!task.Fail(reason, DateTimeOffset.UtcNow))
        {
            return;
        }

        DownloadsMetrics.RecordFinished(string.Empty, CinomniTelemetry.Outcomes.Failed);
        await PersistAsync(task, historyBefore, Claims(task, c => new DownloadFailed(task.Id, c.IntentId, c.AttemptId, reason)).ToList(), cancellationToken);
        Discard(task.SavePath, new HashSet<string>(StringComparer.Ordinal) { UsenetWorkspace.NzbFile });
    }

    /// <summary>Completes the download with the videos it ended up with, relative to its folder, and tells the acquisition.</summary>
    /// <param name="raised">Events this tick already raised for the task (its start), published in the same commit.</param>
    public async Task<bool> CompleteAsync(
        DownloadTask task,
        int historyBefore,
        IReadOnlyList<(string RelativePath, long Size)> videos,
        CancellationToken cancellationToken,
        IReadOnlyList<IDomainEvent>? raised = null)
    {
        task.SetFiles(videos.Select((video, index) => (index, video.RelativePath, video.Size, FilePriorityLevel.Normal)));
        var now = DateTimeOffset.UtcNow;
        var events = new List<IDomainEvent>(raised ?? []);
        if (task.MarkDownloading(now))
        {
            events.AddRange(Claims(task, c => new DownloadStarted(task.Id, c.IntentId, c.AttemptId, string.Empty)));
        }

        var completed = task.MarkCompleted(task.SavePath, now);
        if (completed)
        {
            DownloadsMetrics.RecordFinished(string.Empty, CinomniTelemetry.Outcomes.Completed);
            var units = task.Units.Count > 0 ? task.Units.Select(u => u.UnitId).ToList() : new List<Guid> { task.WorkId };
            var files = task.Files.OrderBy(f => f.Index).Select(f => new DownloadedFile(f.Index, f.Path, f.Size)).ToList();
            events.AddRange(Claims(task, c => new DownloadCompleted(
                task.Id, c.IntentId, c.AttemptId, task.WorkId, c.TargetId, string.Empty, task.SavePath, units, files)));
        }

        await PersistAsync(task, historyBefore, events, cancellationToken);
        return completed;
    }

    /// <summary>Removes everything in the folder but <paramref name="keep"/>; a folder that will not go is logged, not fatal.</summary>
    public void Discard(string savePath, IReadOnlySet<string> keep)
    {
        try
        {
            UsenetWorkspace.KeepOnly(savePath, keep);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The download is already settled. A file that will not go is the operator's to remove,
            // and unsettling a finished download over it would be worse.
            logger.LogWarning(ex, "The working files of a Usenet download could not be removed.");
        }
    }

    public static IEnumerable<IDomainEvent> Claims(DownloadTask task, Func<DownloadTaskClaim, IDomainEvent> build)
    {
        if (task.Claims.Count == 0)
        {
            return [build(new DownloadTaskClaim { DownloadTaskId = task.Id, IntentId = task.IntentId, AttemptId = task.AttemptId, TargetId = task.TargetId })];
        }

        return task.Claims.Select(build);
    }
}
