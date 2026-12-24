using Cinomni.Catalog.Messaging;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;

namespace Cinomni.Catalog.EventHandlers;

/// <summary>
/// A file that was already on the disk joined the library, so what it plays is available. No target asked
/// for it, which is what the empty target id says.
/// </summary>
public sealed class LibraryFileAdoptedHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileAdopted>
{
    public Task HandleAsync(LibraryFileAdopted domainEvent, CancellationToken cancellationToken = default) =>
        AvailableUnits.EnqueueAsync(
            commandQueue,
            domainEvent.WorkId,
            domainEvent.UnitIds,
            domainEvent.AssetId,
            targetId: Guid.Empty,
            occurrence: $"{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}

/// <summary>
/// Follows a file that went missing, came back, or was replaced by one that does not hold everything it did.
/// Library decides which units that leaves with nothing to play; Catalog only counts them.
/// </summary>
public sealed class MediaAssetAvailabilityChangedHandler(ICommandQueue commandQueue)
    : IEventHandler<MediaAssetAvailabilityChanged>
{
    public Task HandleAsync(MediaAssetAvailabilityChanged domainEvent, CancellationToken cancellationToken = default) =>
        domainEvent.Available
            ? AvailableUnits.EnqueueAsync(
                commandQueue,
                domainEvent.WorkId,
                domainEvent.UnitIds,
                domainEvent.AssetId,
                targetId: Guid.Empty,
                occurrence: $"{domainEvent.AssetId}:{domainEvent.Revision}:back",
                cancellationToken)
            : commandQueue.EnqueueAsync(
                new MarkUnitsUnavailableCommand(domainEvent.WorkId, domainEvent.UnitIds),
                idempotencyKey: $"mark-units-unavailable:{OccurrenceOf(domainEvent)}",
                cancellationToken);

    /// <summary>A file can be replaced after the last report about it, and that is something else that happened to it.</summary>
    private static string OccurrenceOf(MediaAssetAvailabilityChanged change) =>
        change.ReplacedBy is { } successor
            ? $"{change.AssetId}:{change.Revision}:{successor}"
            : $"{change.AssetId}:{change.Revision}";
}
