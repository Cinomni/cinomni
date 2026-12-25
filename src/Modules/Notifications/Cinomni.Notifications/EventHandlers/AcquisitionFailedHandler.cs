using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Notifications.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Notifications.EventHandlers;

/// <summary>
/// Reacts to Acquisition's <see cref="AcquisitionFailed"/> by raising a failure notification. Enqueues a
/// command (the handler runs in the outbox relay's transaction); idempotent by intent + attempt.
/// </summary>
public sealed class AcquisitionFailedHandler(ICommandQueue commandQueue) : IEventHandler<AcquisitionFailed>
{
    public async Task HandleAsync(AcquisitionFailed domainEvent, CancellationToken cancellationToken = default)
    {
        // One notification per time the goal gives up. The attempt says which time it was; the count did
        // before every event carried the attempt, and can repeat now that not every failure is counted.
        var occasion = domainEvent.AttemptId?.ToString() ?? $"{domainEvent.AttemptCount}";
        var dedupKey = $"acquisition-failed:{domainEvent.IntentId}:{occasion}";
        await commandQueue.EnqueueAsync(
            new RaiseNotificationCommand(NotificationKind.AcquisitionFailed, domainEvent.WorkId, domainEvent.Reason, dedupKey),
            idempotencyKey: $"notify:{dedupKey}",
            cancellationToken);
    }
}
