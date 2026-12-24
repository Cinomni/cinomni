using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Cinomni.Downloads.Usenet;
using Cinomni.Kernel.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Application;

/// <summary>
/// Keeps the staging disk from being filled by the downloads themselves. While the storage guard
/// refuses writes there — below its reserve, or the mount is gone — every download in flight is held;
/// when it allows them again, the ones this held go on by themselves.
/// <para>
/// A hold is not a failure: nothing is excluded, no attempt is spent and the progress is kept. Seeding is
/// left alone, because it only reads, and a download a person paused stays paused after the disk
/// recovers.
/// </para>
/// </summary>
public sealed class StorageWatchService(
    DownloadsDbContext dbContext,
    DownloadHolds holds,
    DownloadService downloads,
    IStorageGuard storage,
    TimeProvider clock,
    ILogger<StorageWatchService> logger)
{
    /// <summary>
    /// How long after a hold the engine is still told again to stop. Once is not enough when that one
    /// call timed out — the transfer would go on filling the disk — and for ever would be a call per
    /// held download on every cycle of an outage that may last days.
    /// </summary>
    private static readonly TimeSpan StopAgainFor = TimeSpan.FromMinutes(5);

    /// <summary>One cycle. Safe to run again at once: it changes only what does not match the disk yet.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        var verdict = storage.Check(StorageArea.Staging);
        if (!verdict.Allowed)
        {
            await HoldAsync(verdict, cancellationToken);
            return;
        }

        // Only a positive answer lets go. "The volume could not be read" allows a write that nobody has
        // reason to stop, but it says nothing about a disk that was full a minute ago.
        if (verdict.Reason == StorageReasons.Ok)
        {
            await ReleaseAsync(cancellationToken);
        }
    }

    private async Task HoldAsync(StorageVerdict verdict, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var stopAgainSince = now - StopAgainFor;
        var candidates = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .Where(t => DownloadHolds.InFlightStates.Contains(t.State)
                && (t.StorageHoldSince == null || t.StorageHoldSince > stopAgainSince))
            .ToListAsync(cancellationToken);

        var pending = new List<PendingHoldChange>();
        var heldAlready = new List<DownloadTask>();
        foreach (var task in candidates)
        {
            var read = PendingHoldChange.Read(task);
            if (task.HoldForStorage(verdict.Reason, now))
            {
                pending.Add(read);
            }
            else if (task.InfoHash is { Length: > 0 })
            {
                heldAlready.Add(task);
            }
        }

        if (pending.Count > 0)
        {
            var moved = await holds.WriteAsync(pending, cancellationToken, (_, count) =>
            {
                logger.LogWarning(
                    "The staging storage takes no more writes ({Reason}); holding {HeldCount} download(s) until it does.",
                    verdict.Reason,
                    count);
                return Task.CompletedTask;
            });
            heldAlready.AddRange(DownloadHolds.StateChanged(moved));
        }

        await holds.StopAtTheEngineAsync(heldAlready, cancellationToken);
    }

    private async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        var candidates = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .Where(t => t.StorageHoldSince != null)
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return;
        }

        // A torrent goes back on the network only when its egress is verified, as on every other path that
        // hands one back. Usenet does not use the tunnel, so it does not wait for it.
        var torrentsMayRun = await downloads.MayTransferAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var pending = new List<PendingHoldChange>();
        foreach (var task in candidates)
        {
            if (!torrentsMayRun && !DownloadProtocols.IsUsenet(task.Protocol))
            {
                continue;
            }

            var read = PendingHoldChange.Read(task);
            if (task.ReleaseStorageHold(now))
            {
                pending.Add(read);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        var moved = await holds.WriteAsync(pending, cancellationToken, (_, count) =>
        {
            logger.LogInformation("The staging storage has room again; released {ReleasedCount} download(s).", count);
            return Task.CompletedTask;
        });

        // One a person paused is handed back too, and stopped again at once: a restart during the hold
        // left the engine without it, and resuming it later would be aimed at a torrent nobody holds.
        await holds.StartAtTheEngineAsync(
            [.. moved.Select(change => change.Task).Where(task => task.InfoHash is { Length: > 0 } && !task.IsHeld)],
            cancellationToken);
    }
}
