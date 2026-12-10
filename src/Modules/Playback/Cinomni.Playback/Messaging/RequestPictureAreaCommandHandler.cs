using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Playback.Application;
using Cinomni.Playback.Persistence;

namespace Cinomni.Playback.Messaging;

/// <summary>
/// Records a pending picture-area request for the worker. Idempotent: a version that already has a row,
/// pending or decided, keeps it, so a redelivered command changes nothing.
/// </summary>
public sealed class RequestPictureAreaCommandHandler(PlaybackDbContext dbContext) : ICommandHandler<RequestPictureAreaCommand>
{
    public async Task<Result> HandleAsync(RequestPictureAreaCommand command, CancellationToken cancellationToken = default)
    {
        await PictureAreaRequests.RequestAsync(dbContext, command.VersionId, command.AssetId, DateTimeOffset.UtcNow, cancellationToken);
        return Result.Success();
    }
}
