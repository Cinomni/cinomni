using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Catalog.EventHandlers;

/// <summary>
/// Reacts to Import's <see cref="MediaAvailable"/> by marking the catalog units the asset covers
/// available. Enqueues commands only (the handler runs in the outbox relay's transaction, so every
/// catalog write happens in its own unit of work). Catalog owns and writes its own tables — Library never
/// touches them: Library reaches Catalog through an event, never a write.
/// </summary>
public sealed class MediaAvailableHandler(ICommandQueue commandQueue) : IEventHandler<MediaAvailable>
{
    public Task HandleAsync(MediaAvailable domainEvent, CancellationToken cancellationToken = default) =>
        AvailableUnits.EnqueueAsync(
            commandQueue,
            domainEvent.WorkId,
            domainEvent.UnitIds ?? [],
            domainEvent.AssetId,
            targetId: domainEvent.TargetIds.Count > 0 ? domainEvent.TargetIds[0] : Guid.Empty,
            occurrence: domainEvent.AssetId.ToString(),
            cancellationToken);
}
