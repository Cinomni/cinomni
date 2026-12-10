using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Playback.Messaging;

namespace Cinomni.Playback.EventHandlers;

/// <summary>
/// Reacts to Library's <see cref="MediaAssetRegistered"/> by asking for the new file's picture area, so
/// its black bars are known before anyone presses play. Enqueues a command, as an event handler must:
/// this one runs inside the relay's transaction. One key per version, since the answer is a fact about
/// that file.
/// </summary>
public sealed class MediaAssetRegisteredHandler(ICommandQueue commandQueue) : IEventHandler<MediaAssetRegistered>
{
    public async Task HandleAsync(MediaAssetRegistered domainEvent, CancellationToken cancellationToken = default) =>
        await commandQueue.EnqueueAsync(
            new RequestPictureAreaCommand(domainEvent.AssetId, domainEvent.VersionId),
            idempotencyKey: $"picture-area:{domainEvent.VersionId}",
            cancellationToken);
}
