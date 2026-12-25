using Cinomni.Import.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;

namespace Cinomni.Import.EventHandlers;

/// <summary>
/// The library heard of a file only after the one that replaced it. What the later one had replaced was looked
/// for when it was registered, and this file was not on record then, so it is looked for again. Idempotent by
/// <c>recycle-replaced-files:{overtakenBy}:{assetId}</c>.
/// </summary>
public sealed class MediaAssetOvertakenHandler(ICommandQueue commandQueue) : IEventHandler<MediaAssetOvertaken>
{
    public Task HandleAsync(MediaAssetOvertaken domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new RecycleReplacedFilesCommand(domainEvent.OvertakenBy),
            idempotencyKey: $"recycle-replaced-files:{domainEvent.OvertakenBy}:{domainEvent.AssetId}",
            cancellationToken);
}
