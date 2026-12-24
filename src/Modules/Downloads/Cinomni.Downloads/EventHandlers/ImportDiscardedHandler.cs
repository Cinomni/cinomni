using Cinomni.Downloads.Messaging;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Downloads.EventHandlers;

/// <summary>
/// Reacts to Import's <see cref="ImportDiscarded"/>: an administrator does not want the files of a finished
/// download any more. Enqueues a command, because deleting them is an out-of-process side effect that must
/// be retryable. Idempotent by the import, which can be discarded with its files only once.
/// </summary>
public sealed class ImportDiscardedHandler(ICommandQueue commandQueue) : IEventHandler<ImportDiscarded>
{
    public Task HandleAsync(ImportDiscarded domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new DiscardFilesCommand(domainEvent.DownloadTaskId),
            idempotencyKey: $"discard-downloaded-files:{domainEvent.ImportJobId}",
            cancellationToken);
}
