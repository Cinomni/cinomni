using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Library.EventHandlers;

/// <summary>
/// Reacts to Import's <see cref="MediaAvailable"/> by registering the asset in the library. Enqueues
/// a command (the handler runs in the outbox relay's transaction, so the library write happens in its
/// own unit of work); idempotent by <c>register-media-asset:{assetId}</c>. Import owns the pipeline
/// and publishes the asset; Library owns and persists the rows.
/// </summary>
public sealed class MediaAvailableHandler(ICommandQueue commandQueue) : IEventHandler<MediaAvailable>
{
    public async Task HandleAsync(MediaAvailable domainEvent, CancellationToken cancellationToken = default) =>
        await commandQueue.EnqueueAsync(
            new RegisterMediaAssetCommand(
                domainEvent.AssetId,
                domainEvent.WorkId,
                domainEvent.TargetIds,
                domainEvent.FullPath,
                domainEvent.Size,
                domainEvent.MediaInfo.Container,
                ImportedMedia.Streams(domainEvent.MediaInfo),
                domainEvent.UnitIds,
                ImportedMedia.Quality(domainEvent.Quality),
                ImportedMedia.Duration(domainEvent.MediaInfo),
                ImportedMedia.Bitrate(domainEvent.MediaInfo),
                domainEvent.LandedAt),
            idempotencyKey: $"register-media-asset:{domainEvent.AssetId}",
            cancellationToken);
}
