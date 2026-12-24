using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Library.EventHandlers;

/// <summary>
/// Follows what a scan of the library folders found out about the files behind its assets. Every handler
/// enqueues a command, as the relay's transaction does not include the library context, and every key
/// carries the revision: the same asset goes missing and comes back any number of times.
/// </summary>
public sealed class LibraryFileAdoptedHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileAdopted>
{
    public Task HandleAsync(LibraryFileAdopted domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new AttachMediaFileCommand(
                domainEvent.AssetId,
                domainEvent.WorkId,
                domainEvent.UnitIds,
                domainEvent.FullPath,
                domainEvent.Size,
                ImportedMedia.Streams(domainEvent.MediaInfo),
                domainEvent.Revision,
                ImportedMedia.Origin(domainEvent.Origin),
                ImportedMedia.Quality(domainEvent.Quality),
                domainEvent.Edition,
                ImportedMedia.Duration(domainEvent.MediaInfo),
                ImportedMedia.Bitrate(domainEvent.MediaInfo)),
            idempotencyKey: $"attach-media-file:{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}

/// <summary>The file behind an asset changed, was exchanged for another copy, or came back.</summary>
public sealed class LibraryFileReplacedHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileReplaced>
{
    public Task HandleAsync(LibraryFileReplaced domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new AttachMediaFileCommand(
                domainEvent.AssetId,
                domainEvent.WorkId,
                domainEvent.UnitIds,
                domainEvent.FullPath,
                domainEvent.Size,
                ImportedMedia.Streams(domainEvent.MediaInfo),
                domainEvent.Revision,
                ImportedMedia.Origin(domainEvent.Origin),
                ImportedMedia.Quality(domainEvent.Quality),
                domainEvent.Edition,
                ImportedMedia.Duration(domainEvent.MediaInfo),
                ImportedMedia.Bitrate(domainEvent.MediaInfo)),
            idempotencyKey: $"attach-media-file:{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}

/// <summary>The disk no longer has the file: the asset waits for it.</summary>
public sealed class LibraryFileMissingHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileMissing>
{
    public Task HandleAsync(LibraryFileMissing domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new TakeMediaFileAwayCommand(domainEvent.AssetId, domainEvent.Revision, ForGood: false),
            idempotencyKey: $"take-media-file-away:{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}

/// <summary>The folder was removed from the library, or the file turned out to be something else.</summary>
public sealed class LibraryFileForgottenHandler(ICommandQueue commandQueue) : IEventHandler<LibraryFileForgotten>
{
    public Task HandleAsync(LibraryFileForgotten domainEvent, CancellationToken cancellationToken = default) =>
        commandQueue.EnqueueAsync(
            new TakeMediaFileAwayCommand(domainEvent.AssetId, domainEvent.Revision, ForGood: true),
            idempotencyKey: $"take-media-file-away:{domainEvent.AssetId}:{domainEvent.Revision}",
            cancellationToken);
}
