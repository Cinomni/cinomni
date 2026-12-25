using Cinomni.Downloads.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Downloads.Messaging;

/// <summary>Drops the torrents a goal no longer needs (⇠ Acquisition's AcquisitionCancelled, AcquisitionSucceeded, AcquisitionAttemptFailed).</summary>
public sealed class RemoveGoalDownloadsCommandHandler(DownloadService service)
    : ICommandHandler<RemoveGoalDownloadsCommand>
{
    public async Task<Result> HandleAsync(RemoveGoalDownloadsCommand command, CancellationToken cancellationToken = default)
    {
        await service.RemoveForGoalAsync(
            command.IntentId, command.DeleteFiles, command.AttemptId, command.InFlightOnly, command.LastAttemptId, cancellationToken);
        return Result.Success();
    }
}
