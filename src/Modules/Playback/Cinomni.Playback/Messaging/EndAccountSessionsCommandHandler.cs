using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Messaging;

/// <summary>
/// Closes the account's open sessions through the same closer a viewer pressing stop uses, so the
/// transcode is stopped and its output reclaimed. Idempotent: a session already over is not open, and
/// a redelivery finds nothing to do.
/// </summary>
public sealed class EndAccountSessionsCommandHandler(PlaybackDbContext dbContext, SessionCloser closer)
    : ICommandHandler<EndAccountSessionsCommand>
{
    public async Task<Result> HandleAsync(EndAccountSessionsCommand command, CancellationToken cancellationToken = default)
    {
        var open = await dbContext.Sessions
            .AsNoTracking()
            .Where(s => s.UserId == command.UserId && s.State != PlaybackState.Completed && s.State != PlaybackState.Failed)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in open)
        {
            await closer.CloseAsync(id, PlaybackEndReason.AccessRevoked, cancellationToken);
        }

        return Result.Success();
    }
}
