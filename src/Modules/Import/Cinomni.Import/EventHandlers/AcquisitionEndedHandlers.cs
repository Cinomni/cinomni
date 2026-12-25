using Cinomni.Acquisition.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Import.EventHandlers;

/// <summary>
/// Reacts to the three ways an acquisition attempt ends without this module: it failed, its goal was met,
/// or the goal was cancelled. An import of it that has not landed anything yet must not do so later, when
/// nobody waits for it. Enqueues a command, as this runs in the relay's transaction; idempotent by the
/// event.
/// </summary>
public sealed class AcquisitionEndedHandlers(ICommandQueue commandQueue)
    : IEventHandler<AcquisitionAttemptFailed>,
        IEventHandler<AcquisitionSucceeded>,
        IEventHandler<AcquisitionCancelled>
{
    public Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default) =>
        EnqueueAsync(domainEvent, domainEvent.IntentId, domainEvent.AttemptId, cancellationToken);

    public Task HandleAsync(AcquisitionSucceeded domainEvent, CancellationToken cancellationToken = default) =>
        EnqueueAsync(domainEvent, domainEvent.IntentId, domainEvent.AttemptId, cancellationToken);

    public Task HandleAsync(AcquisitionCancelled domainEvent, CancellationToken cancellationToken = default) =>
        EnqueueAsync(domainEvent, domainEvent.IntentId, domainEvent.AttemptId, cancellationToken);

    private Task EnqueueAsync(
        DomainEvent domainEvent, Guid intentId, Guid? attemptId, CancellationToken cancellationToken) =>
        commandQueue.EnqueueAsync(
            new StandDownImportsCommand(intentId, attemptId, domainEvent.OccurredAt),
            idempotencyKey: $"stand-down-imports:{domainEvent.EventId}",
            cancellationToken);
}
