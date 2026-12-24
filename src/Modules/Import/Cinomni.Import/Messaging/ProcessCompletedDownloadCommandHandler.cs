using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Messaging;

/// <summary>Runs <see cref="ProcessCompletedDownloadCommand"/> through the import processor (⇠ DownloadCompleted).</summary>
public sealed class ProcessCompletedDownloadCommandHandler(IImportProcessor processor, ImportRecovery recovery)
    : ICommandHandler<ProcessCompletedDownloadCommand>, ICommandExhaustedHandler<ProcessCompletedDownloadCommand>
{
    public async Task<Result> HandleAsync(ProcessCompletedDownloadCommand command, CancellationToken cancellationToken = default)
    {
        await processor.ProcessCompletedDownloadAsync(
            command.DownloadTaskId,
            command.IntentId,
            command.AttemptId,
            command.WorkId,
            command.TargetId,
            command.ContentPath,
            command.UnitIds,
            cancellationToken);
        return Result.Success();
    }

    /// <summary>
    /// The event that queued this is not coming again, and neither is the command: unless the job is put
    /// off here, nothing imports a download that finished.
    /// </summary>
    public Task HandleExhaustedAsync(ProcessCompletedDownloadCommand command, CancellationToken cancellationToken = default) =>
        recovery.GiveUpOnAttemptAsync(command, cancellationToken);
}
