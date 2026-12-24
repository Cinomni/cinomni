using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Application;

/// <summary>
/// One decided change of a hold: the task, the row as it was read, and the history the aggregate
/// produced. The "as read" halves are what the write predicate re-asserts, so a row that changed
/// underneath is recognised instead of overwritten.
/// </summary>
internal sealed record PendingHoldChange(
    DownloadTask Task,
    DownloadState WasIn,
    bool WasNetworkHeld,
    bool WasStorageHeld,
    int HistoryBefore)
{
    /// <summary>
    /// Captures the row before the aggregate is asked to decide anything. Taken first because
    /// everything below compares the decision against the row as it was read, and the aggregate
    /// has overwritten that by the time it answers.
    /// </summary>
    public static PendingHoldChange Read(DownloadTask task) => new(
        task, task.State, task.NetworkHoldSince is not null, task.StorageHoldSince is not null, task.History.Count);

    /// <summary>The history lines this decision added.</summary>
    public IEnumerable<DownloadHistoryRecord> NewHistory => Task.History.Skip(HistoryBefore);

    /// <summary>Whether the decision moved the task's state, which is what the engine must hear about.</summary>
    public bool StateChanged => Task.State != WasIn;
}

/// <summary>
/// Writes the holds the two watches decide — the tunnel's and the disk's — and carries them to the
/// engine. Shared because both are a second writer over rows the status pump owns, and both have to stop
/// and start real transfers after the row says so.
/// </summary>
public sealed class DownloadHolds(
    DownloadsDbContext dbContext,
    IUnitOfWork unitOfWork,
    ITorrentEngine engine,
    IServiceScopeFactory scopes,
    ILogger<DownloadHolds> logger)
{
    /// <summary>The states a hold applies to: everything the engine is still working on.</summary>
    internal static readonly DownloadState[] InFlightStates =
    [
        DownloadState.Queued, DownloadState.ResolvingMetadata,
        DownloadState.Checking, DownloadState.Downloading, DownloadState.Paused,
    ];

    /// <summary>The torrents among the written changes whose state moved.</summary>
    internal static IReadOnlyList<DownloadTask> StateChanged(IReadOnlyList<PendingHoldChange> written) =>
        [.. written.Where(change => change.StateChanged && change.Task.InfoHash is { Length: > 0 }).Select(change => change.Task)];

    /// <summary>
    /// Commits the decided changes and whatever the caller announces with them, in one unit of work, and
    /// answers with the ones that were written.
    /// <para>
    /// Each row is updated under a predicate that repeats what the snapshot assumed — the state it was
    /// read in, and whether it was already held. A watch is a second writer over rows the status
    /// pump owns, and a plain tracked update would carry a snapshot taken before a fifteen-second call
    /// timeout: a download that completed in that window would be silently reverted to <c>Paused</c>,
    /// its terminal state lost and its completion event re-emitted on release. A row that moved under
    /// us simply does not match, and is left to the next cycle.
    /// </para>
    /// </summary>
    internal async Task<IReadOnlyList<PendingHoldChange>> WriteAsync(
        IReadOnlyList<PendingHoldChange> pending,
        CancellationToken cancellationToken,
        Func<CancellationToken, int, Task> announce)
    {
        var written = new List<PendingHoldChange>();

        await unitOfWork.ExecuteAsync(async token =>
        {
            // Whatever the caller changed goes first, so the statements below run against a context
            // with nothing pending: a set-based update does not see the change tracker.
            await dbContext.SaveChangesAsync(token);

            foreach (var entry in pending)
            {
                var task = entry.Task;
                var rows = dbContext.Tasks.Where(t => t.Id == task.Id && t.State == entry.WasIn);
                rows = entry.WasNetworkHeld
                    ? rows.Where(t => t.NetworkHoldSince != null)
                    : rows.Where(t => t.NetworkHoldSince == null);
                rows = entry.WasStorageHeld
                    ? rows.Where(t => t.StorageHoldSince != null)
                    : rows.Where(t => t.StorageHoldSince == null);

                var updated = await rows.ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(t => t.State, task.State)
                        .SetProperty(t => t.NetworkHoldSince, task.NetworkHoldSince)
                        .SetProperty(t => t.NetworkHoldReason, task.NetworkHoldReason)
                        .SetProperty(t => t.StorageHoldSince, task.StorageHoldSince)
                        .SetProperty(t => t.StorageHoldReason, task.StorageHoldReason)
                        .SetProperty(t => t.DownloadRate, task.DownloadRate)
                        .SetProperty(t => t.UploadRate, task.UploadRate)
                        .SetProperty(t => t.LastProgressAt, task.LastProgressAt)
                        .SetProperty(t => t.UpdatedAt, task.UpdatedAt),
                    token);

                if (updated == 0)
                {
                    continue; // the row moved while the decision was being taken; not ours to write
                }

                written.Add(entry);
                dbContext.History.AddRange(entry.NewHistory);
            }

            await dbContext.SaveChangesAsync(token);
            await announce(token, written.Count);
        }, cancellationToken);

        return written;
    }

    /// <summary>
    /// Tells the engine to stop the transfers this cycle held. Best effort, and deliberately outside
    /// the unit of work: the durable decision is already committed and an engine that cannot be
    /// reached must not roll it back.
    /// <para>
    /// It matters for the tunnel because the sidecar's own session-wide pause is absent in precisely the
    /// cases where this backend is the only guard left — a sidecar too old to answer the question, a
    /// control credential that does not match, a tunnel device the sidecar was never given. Without this
    /// call the notification, the history line and the whole interface would say "held" while libtorrent
    /// kept transferring, which is worse than having no kill-switch at all. For the disk there is no
    /// other stop: the engine would write until the volume is full.
    /// </para>
    /// </summary>
    internal async Task StopAtTheEngineAsync(IReadOnlyList<DownloadTask> tasks, CancellationToken cancellationToken)
    {
        var failed = 0;
        Exception? last = null;
        foreach (var task in tasks)
        {
            try
            {
                await engine.PauseAsync(task.InfoHash!, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failed += 1;
                last = ex;
            }
        }

        if (failed > 0)
        {
            // Counts only: an info-hash names what a household is transferring and does not belong in
            // a log an operator pastes into an issue.
            logger.LogWarning(
                last,
                "Could not stop {FailedCount} of {TotalCount} held transfer(s) at the engine; they are "
                + "recorded as held and may still be running.",
                failed,
                tasks.Count);
        }
    }

    /// <summary>
    /// The counterpart: the transfers this cycle released have to start again.
    /// <para>
    /// They are <b>re-established from their checkpoints</b>, not resumed. The commonest cause of a
    /// hold is <c>sidecar-unreachable</c>, and the commonest cause of that is the sidecar process
    /// restarting — which clears every torrent it held. A resume aimed at an info-hash nobody holds
    /// succeeds, transfers nothing, and leaves the row saying <c>Downloading</c> with progress and a
    /// valid checkpoint for ever: no timeout, no failure, and an interface telling the household the
    /// download is running. Re-adding is idempotent at the engine, so it is right either way — and for a
    /// torrent that stopped on a full disk it is also what clears the engine's error.
    /// </para>
    /// <para>
    /// Outside the unit of work and best effort, like the stop: the durable release is already
    /// committed, and an engine that cannot be reached must not roll it back. What is left behind then
    /// is an unheld task the next start re-establishes, which is the ordinary recovery path.
    /// </para>
    /// </summary>
    internal async Task StartAtTheEngineAsync(IReadOnlyList<DownloadTask> tasks, CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        try
        {
            // Its own scope, and not merely for tidiness: this cycle's context is still tracking the
            // aggregate graph the release just committed, and the re-establish loads the same rows
            // again to write its own history against them. Two live graphs of one task in one context
            // is an identity conflict, and the price of getting it wrong is the transfer silently not
            // coming back — which is the very failure this call exists to remove.
            await using var scope = scopes.CreateAsyncScope();
            var reEstablished = await scope.ServiceProvider
                .GetRequiredService<DownloadService>()
                .ReEstablishAsync([.. tasks.Select(task => task.Id)], cancellationToken);
            if (reEstablished < tasks.Count)
            {
                logger.LogWarning(
                    "Could not re-establish {FailedCount} of {TotalCount} released transfer(s) at the engine; "
                    + "they are recorded as running and are re-established on the next start.",
                    tasks.Count - reEstablished,
                    tasks.Count);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Could not re-establish {TotalCount} released transfer(s) at the engine; they are recorded "
                + "as running and are re-established on the next start.",
                tasks.Count);
        }
    }
}
