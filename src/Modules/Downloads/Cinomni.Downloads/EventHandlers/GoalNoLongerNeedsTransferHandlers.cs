using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Downloads.EventHandlers;

/// <summary>
/// Reacts to a goal that no longer needs the transfer it has in flight: a person called its attempt off, or
/// the goal was met some other way. Enqueues a command that withdraws that goal's claim, and drops the
/// transfer itself only when no other goal waits on it. Files already finished are never touched: a
/// completed or seeding download is somebody's, and the import decides about it.
/// </summary>
public sealed class GoalNoLongerNeedsTransferHandlers(ICommandQueue commandQueue)
    : IEventHandler<AcquisitionAttemptFailed>, IEventHandler<AcquisitionSucceeded>
{
    public Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default) =>
        domainEvent.Code == AcquisitionFailureCodes.CancelledByPerson
            ? commandQueue.EnqueueAsync(
                new RemoveGoalDownloadsCommand(
                    domainEvent.IntentId, DeleteFiles: false, domainEvent.AttemptId, InFlightOnly: true, domainEvent.AttemptId),
                idempotencyKey: $"release-attempt-downloads:{domainEvent.AttemptId}",
                cancellationToken)
            : Task.CompletedTask;

    public Task HandleAsync(AcquisitionSucceeded domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new RemoveGoalDownloadsCommand(
                domainEvent.IntentId, DeleteFiles: false, AttemptId: null, InFlightOnly: true, domainEvent.AttemptId),
            idempotencyKey: $"release-met-goal-downloads:{domainEvent.IntentId}",
            cancellationToken);
}
