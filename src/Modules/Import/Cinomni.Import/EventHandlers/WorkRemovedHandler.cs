using Cinomni.Catalog.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Import.EventHandlers;

/// <summary>
/// Lets go of the files of a removed work in the library folders, and deletes the ones Import put there —
/// the latter only when the administrator asked for the files to go too. Enqueues commands: deleting files
/// is an out-of-process side effect that must be retryable, and this runs inside the relay's transaction.
/// Idempotent by <c>release-work-files:{workId}</c> and <c>delete-work-files:{workId}</c>.
/// </summary>
public sealed class WorkRemovedHandler(ICommandQueue commandQueue) : IEventHandler<WorkRemoved>
{
    public async Task HandleAsync(WorkRemoved domainEvent, CancellationToken cancellationToken = default)
    {
        await commandQueue.EnqueueAsync(
            new ReleaseWorkFilesCommand(domainEvent.WorkId, domainEvent.DeleteFiles),
            idempotencyKey: $"release-work-files:{domainEvent.WorkId}",
            cancellationToken);

        if (!domainEvent.DeleteFiles)
        {
            return;
        }

        await commandQueue.EnqueueAsync(
            new DeleteWorkFilesCommand(domainEvent.WorkId),
            idempotencyKey: $"delete-work-files:{domainEvent.WorkId}",
            cancellationToken);
    }
}
