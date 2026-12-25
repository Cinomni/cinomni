using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Monitoring.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Monitoring.EventHandlers;

/// <summary>
/// A file that was already on the disk joined the library: whoever was watching for what it plays can stop
/// looking. Adopting a folder that holds something the household also monitors must not end in a second
/// copy being downloaded.
/// <para>
/// There is deliberately no counterpart for a file that goes missing. Somebody taking a file away is not a
/// request to have it fetched again.
/// </para>
/// </summary>
public sealed class LibraryFileAdoptedHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileAdopted>
{
    public Task HandleAsync(LibraryFileAdopted domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new MarkUnitsSatisfiedCommand(domainEvent.WorkId, domainEvent.AssetId, domainEvent.UnitIds),
            idempotencyKey: $"units-satisfied:{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}
