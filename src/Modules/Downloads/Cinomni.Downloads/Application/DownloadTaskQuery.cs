using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Operations.Settings;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Downloads.Application;

/// <summary>Read model over the download tasks and their file/history trail (the Downloads read side).</summary>
public sealed class DownloadTaskQuery(
    DownloadsDbContext dbContext,
    TunnelOptions tunnel,
    ILiveOptions<TransferLimits> limits,
    TimeProvider clock) : IDownloadQuery
{
    /// <summary>
    /// How long a transfer has to stand still before it is shown as stalled. Shorter pauses are how
    /// torrents work, and a warning that comes and goes every minute is one nobody reads.
    /// </summary>
    private static readonly TimeSpan WorthMentioningAfter = TimeSpan.FromMinutes(10);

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
                t.LastFailureClass,
                t.LastFailureCode,
                t.AttemptId,
                t.CreatedAt,
                Claimed = t.Claims.Select(c => c.AttemptId).ToList(),
            })
            .ToListAsync(cancellationToken);

        var found = tasks
            .SelectMany(t => t.Claimed.Append(t.AttemptId).Distinct().Select(attemptId => (AttemptId: attemptId, Task: t)))
            .Where(pair => attemptIds.Contains(pair.AttemptId))
            .GroupBy(pair => pair.AttemptId)
            .Select(group => group.OrderByDescending(pair => pair.Task.CreatedAt).First())
            .Select(pair =>
            {
                var status = StatusOf(pair.Task.State, pair.Task.ContentPath);
                return new AttemptDownload(
                    pair.AttemptId,
                    status,
                    pair.Task.Id,
                    status == AttemptDownloadStatus.Failed
                        ? FailureOf(pair.Task.State, pair.Task.LastError, pair.Task.LastFailureClass, pair.Task.LastFailureCode)
                        : null);
            })
            .ToDictionary(download => download.AttemptId);

        var withoutTask = attemptIds.Where(id => !found.ContainsKey(id)).ToList();
        var believedSince = clock.GetUtcNow() - WaitingDownload.BelievedFor;
        var waiting = withoutTask.Count == 0
            ? []
            : await dbContext.Waiting
                .AsNoTracking()
                .Where(w => withoutTask.Contains(w.AttemptId) && w.AbandonedAt == null && w.LastTriedAt >= believedSince)
                .Select(w => w.AttemptId)
                .ToListAsync(cancellationToken);

        return [.. found.Values, .. waiting.Select(id => new AttemptDownload(id, AttemptDownloadStatus.Waiting, null))];
    }

    public async Task<IReadOnlyList<WaitingDownloadSummary>> ListWaitingAsync(CancellationToken cancellationToken = default)
    {
        var believedSince = clock.GetUtcNow() - WaitingDownload.BelievedFor;
        var waiting = await dbContext.Waiting
            .AsNoTracking()
            .Where(w => w.AbandonedAt == null && w.LastTriedAt >= believedSince)
            .OrderBy(w => w.Since)
            .ToListAsync(cancellationToken);

        return waiting
            .Select(w => new WaitingDownloadSummary(w.AttemptId, w.IntentId, w.WorkId, w.Why, w.Since, w.Tries, w.NextTryAt))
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

    private static Failure FailureOf(DownloadState state, string? error, string? failureClass, string? code) =>
        state is DownloadState.Removed
            ? new Failure(DownloadService.RemovedBeforeFinishing, FailureClass.Manual, DownloadFailureCodes.Removed)
            : new Failure(
                error ?? "The download failed.", FailureClasses.Parse(failureClass), code ?? DownloadFailureCodes.EngineError);

    private DownloadTaskSummary ToSummary(DownloadTask task)
    {
        var inForce = limits.Current;
        var stalledSince = task.StillSince is { } still && clock.GetUtcNow() - still >= WorthMentioningAfter
            ? still
            : (DateTimeOffset?)null;

        return new DownloadTaskSummary(
            new DownloadTaskId(task.Id),
            task.InfoHash ?? string.Empty,
            task.Name,
            task.State,
            task.Progress,
            task.DownloadRate,
            task.UploadRate,
            task.NumPeers,
            task.NumSeeds,
            task.IsNetworkHeld,
            GoalsServed(task),
            task.IsStorageHeld,
            HoldCodeOf(task),
            task.StorageHoldSince ?? task.NetworkHoldSince,
            stalledSince,
            stalledSince + task.PatienceFor(inForce.StallTimeout, inForce.MetadataTimeout),
            task.LastFailure,
            task.DeletesFilesAfterSeeding);
    }

    /// <summary>What is holding a task. The disk first when both are: it is the one a person has to do something about.</summary>
    private static string? HoldCodeOf(DownloadTask task) =>
        task.IsStorageHeld ? StorageHoldException.CodeOf(task.StorageHoldReason)
        : task.IsNetworkHeld ? DownloadFailureCodes.NetworkHeld
        : null;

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
