using Cinomni.Acquisition.Contracts;
using Cinomni.Decision.Messaging;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Decision.EventHandlers;

/// <summary>
/// Reacts to Acquisition's <see cref="AcquisitionAttemptFailed"/> by excluding that release from that
/// goal. Enqueues a command, as an event handler must: it runs inside the relay's transaction.
/// <para>
/// Only when the release was to blame. A full disk, a mount that went away or an indexer that did not
/// answer says nothing about the release, and excluding it would leave the goal with a worse one, or
/// with none, once the problem is gone.
/// </para>
/// </summary>
public sealed class AcquisitionAttemptFailedHandler(ICommandQueue commandQueue) : IEventHandler<AcquisitionAttemptFailed>
{
    public async Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default)
    {
        if (FailureClasses.Parse(domainEvent.FailureClass) != FailureClass.Release)
        {
            return;
        }

        await commandQueue.EnqueueAsync(
            new ExcludeReleaseForTargetCommand(domainEvent.TargetId, domainEvent.ReleaseGuid, domainEvent.Reason),
            idempotencyKey: $"exclude-release-for-target:{domainEvent.AttemptId}",
            cancellationToken);
    }
}
