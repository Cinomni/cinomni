using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Monitoring.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Monitoring.EventHandlers;

/// <summary>
/// Reacts to Acquisition's <see cref="AcquisitionSearchDue"/>: a goal has waited out its last failure and
/// wants its target searched again. Monitoring owns the cadence, so it is asked rather than bypassed.
/// Idempotent by the goal and the time its search was due.
/// </summary>
public sealed class AcquisitionSearchDueHandler(ICommandQueue commandQueue) : IEventHandler<AcquisitionSearchDue>
{
    public async Task HandleAsync(AcquisitionSearchDue domainEvent, CancellationToken cancellationToken = default) =>
        await commandQueue.EnqueueAsync(
            new SearchTargetAgainCommand(domainEvent.TargetId),
            idempotencyKey: $"search-target-again:{domainEvent.IntentId}:{domainEvent.DueAt.UtcTicks}",
            cancellationToken);
}
