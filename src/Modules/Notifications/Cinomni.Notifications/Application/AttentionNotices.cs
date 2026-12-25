using Cinomni.Notifications.Contracts;
using Cinomni.Notifications.Messaging;
using Cinomni.Notifications.Persistence;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Notifications.Application;

/// <summary>
/// Raises one administrator notification per condition that needs a person, and clears it once the
/// condition is gone. A notice's key is its identity, so a watch that runs every few minutes raises it once
/// however long the condition lasts, and a redelivery raises nothing. Raising goes through the same command
/// every other notification does, so it is delivered to the channels the same way.
/// </summary>
public sealed class AttentionNotices(
    NotificationsDbContext dbContext,
    IUnitOfWork unitOfWork,
    ICommandQueue commandQueue,
    TimeProvider clock) : IAttentionNotices
{
    /// <summary>What every dedup key of this kind starts with; nothing else in the inbox does.</summary>
    internal const string KeyPrefix = "attention:";

    public async Task SyncAsync(IReadOnlyList<AttentionNotice> current, CancellationToken cancellationToken = default)
    {
        var keys = current.Select(n => KeyPrefix + n.Key).ToHashSet(StringComparer.Ordinal);

        // What is gone first, so a condition that came back under a new key is not cleared with its old one
        // after being raised.
        var open = await dbContext.Notifications
            .AsNoTracking()
            .Where(n => n.DedupKey.StartsWith(KeyPrefix))
            .Select(n => new { n.Id, n.DedupKey })
            .ToListAsync(cancellationToken);
        var gone = open.Where(n => !keys.Contains(n.DedupKey)).Select(n => n.Id).ToList();
        if (gone.Count > 0)
        {
            await unitOfWork.ExecuteAsync(
                token => dbContext.Notifications.Where(n => gone.Contains(n.Id)).ExecuteDeleteAsync(token),
                cancellationToken);
        }

        var known = open.Select(n => n.DedupKey).ToHashSet(StringComparer.Ordinal);
        foreach (var notice in current)
        {
            var dedupKey = KeyPrefix + notice.Key;
            if (known.Contains(dedupKey))
            {
                continue;
            }

            await commandQueue.EnqueueAsync(
                new RaiseNotificationCommand(
                    NotificationKind.NeedsAttention, WorkId: null, Detail: null, dedupKey,
                    Title: notice.Title, Body: notice.Body, Severity: notice.Severity),
                // A condition that clears and comes back under the same key is a new notice, so the queue must not
                // remember the last one: the command that raises it ignores a notice that is still there.
                idempotencyKey: $"notify:{dedupKey}:{clock.GetUtcNow().UtcTicks}",
                cancellationToken);
        }
    }
}
