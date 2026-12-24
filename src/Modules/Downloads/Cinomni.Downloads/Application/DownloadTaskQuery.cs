using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Downloads.Application;

/// <summary>Read model over the download tasks and their file/history trail (the Downloads read side).</summary>
public sealed class DownloadTaskQuery(DownloadsDbContext dbContext, TunnelOptions tunnel) : IDownloadQuery
{
    private static readonly DownloadState[] ActiveStates =
    [
        DownloadState.Queued, DownloadState.ResolvingMetadata, DownloadState.Checking,
        DownloadState.Downloading, DownloadState.Paused, DownloadState.Completed, DownloadState.Seeding,
    ];

    public async Task<IReadOnlyList<DownloadTaskSummary>> ListActiveAsync(CancellationToken cancellationToken = default)
    {
        var tasks = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.Claims)
            .AsSplitQuery()
            .Where(t => ActiveStates.Contains(t.State))
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);

        return tasks.Select(ToSummary).ToList();
    }

    public async Task<DownloadTaskDetail?> GetAsync(DownloadTaskId id, CancellationToken cancellationToken = default)
    {
        var task = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.Files)
            .Include(t => t.History)
            .Include(t => t.Claims)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == id.Value, cancellationToken);
        if (task is null)
        {
            return null;
        }

        var files = task.Files
            .OrderBy(f => f.Index)
            .Select(f => new DownloadFileSummary(f.Index, f.Path, f.Size, f.Priority))
            .ToList();

        var history = task.History
            .OrderBy(h => h.Seq)
            .Select(h => new DownloadHistoryEntry(h.Seq, h.FromState, h.ToState, h.Trigger, h.OccurredAt, h.Note))
            .ToList();

        return new DownloadTaskDetail(ToSummary(task), files, history);
    }

    /// <summary>
    /// The persisted egress state and how many downloads it is currently holding. Answered from what
    /// the last observation wrote rather than by taking a new one: this is a read, and an operator
    /// refreshing a page must not be able to drive gRPC calls to the sidecar.
    /// </summary>
    public async Task<TunnelEgressStatus> GetTunnelStatusAsync(CancellationToken cancellationToken = default)
    {
        var state = await dbContext.TunnelState
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == TunnelStateRecord.SingletonId, cancellationToken);

        var held = await dbContext.Tasks
            .AsNoTracking()
            .CountAsync(t => t.NetworkHoldSince != null, cancellationToken);

        state ??= TunnelStateRecord.Initial(DateTimeOffset.UtcNow);
        return state.ToStatus(tunnel.IsConfigured, tunnel.LossPolicy, held);
    }

    /// <summary>
    /// Read through the claims, not through the task's own attempt: two goals that picked the same torrent
    /// share one task, and each of them has to be told what became of it.
    /// </summary>
    public async Task<IReadOnlyList<AttemptDownload>> FindByAttemptsAsync(
        IReadOnlyCollection<Guid> attemptIds, CancellationToken cancellationToken = default)
    {
        if (attemptIds.Count == 0)
        {
            return [];
        }

        var tasks = await dbContext.Tasks
            .AsNoTracking()
            .Where(t => attemptIds.Contains(t.AttemptId) || t.Claims.Any(c => attemptIds.Contains(c.AttemptId)))
            .Select(t => new
            {
                t.Id,
                t.State,
                t.ContentPath,
                t.LastError,
                t.AttemptId,
                t.CreatedAt,
                Claimed = t.Claims.Select(c => c.AttemptId).ToList(),
            })
            .ToListAsync(cancellationToken);

        return tasks
            .SelectMany(t => t.Claimed.Append(t.AttemptId).Distinct().Select(attemptId => (AttemptId: attemptId, Task: t)))
            .Where(pair => attemptIds.Contains(pair.AttemptId))
            .GroupBy(pair => pair.AttemptId)
            .Select(group => group.OrderByDescending(pair => pair.Task.CreatedAt).First())
            .Select(pair => new AttemptDownload(
                pair.AttemptId,
                StatusOf(pair.Task.State, pair.Task.ContentPath),
                pair.Task.Id,
                StatusOf(pair.Task.State, pair.Task.ContentPath) == AttemptDownloadStatus.Failed
                    ? FailureOf(pair.Task.State, pair.Task.LastError)
                    : null))
            .ToList();
    }

    /// <summary>
    /// A removed task finished if it had content to hand over: seeding ends in Removed too, and a download
    /// that was imported and then stopped seeding did not fail.
    /// </summary>
    private static AttemptDownloadStatus StatusOf(DownloadState state, string? contentPath) => state switch
    {
        DownloadState.Completed or DownloadState.Seeding => AttemptDownloadStatus.Completed,
        DownloadState.Removed when contentPath is not null => AttemptDownloadStatus.Completed,
        DownloadState.Removed or DownloadState.Error => AttemptDownloadStatus.Failed,
        _ => AttemptDownloadStatus.Working,
    };

    private static Failure FailureOf(DownloadState state, string? error) => state is DownloadState.Removed
        ? new Failure("The download was removed before it finished.", FailureClass.Manual, DownloadFailureCodes.Removed)
        : new Failure(error ?? "The download failed.", FailureClass.Release, DownloadFailureCodes.EngineError);

    private static DownloadTaskSummary ToSummary(DownloadTask task) => new(
        new DownloadTaskId(task.Id),
        task.InfoHash ?? string.Empty,
        task.Name,
        task.State,
        task.Progress,
        task.DownloadRate,
        task.UploadRate,
        task.NumPeers,
        task.NumSeeds,
        task.NetworkHoldSince is not null,
        GoalsServed(task));

    /// <summary>
    /// The originating goal first, then any that attached later, each once. The task's own
    /// <see cref="DownloadTask.IntentId"/> is included even without its claim row, so a task written
    /// before claims existed still names the goal it was created for.
    /// </summary>
    private static IReadOnlyList<Guid> GoalsServed(DownloadTask task) =>
        task.Claims
            .OrderBy(c => c.CreatedAt)
            .Select(c => c.IntentId)
            .Prepend(task.IntentId)
            .Distinct()
            .ToList();
}
