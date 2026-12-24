using Cinomni.Import.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;

namespace Cinomni.Import.EventHandlers;

/// <summary>
/// The library plays a new file, and only now is the one it replaced not needed any more. Enqueues a
/// command, because moving files must be retryable and this runs inside the relay's transaction. Idempotent
/// by <c>recycle-replaced-files:{assetId}</c>.
/// </summary>
public sealed class MediaAssetRegisteredHandler(ICommandQueue commandQueue) : IEventHandler<MediaAssetRegistered>
{
    public async Task HandleAsync(MediaAssetRegistered domainEvent, CancellationToken cancellationToken = default)
    {
        // A file somebody had replaces nothing: whatever the library played before stays beside it.
        if (domainEvent.Adopted)
        {
            return;
        }

        await commandQueue.EnqueueAsync(
            new RecycleReplacedFilesCommand(domainEvent.AssetId),
            idempotencyKey: $"recycle-replaced-files:{domainEvent.AssetId}",
            cancellationToken);
    }
}
