using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Messaging;

/// <summary>
/// Runs <see cref="RetryImportJobCommand"/> through the import processor. The command carries only the job
/// id, because everything the drive needs is already on the job — the download it imports, the correlation
/// it echoes, the staging path it scans and the unit scope it resolves against. Reconstructing that from a
/// command payload would let the two disagree.
/// </summary>
public sealed class RetryImportJobCommandHandler(
    ImportDbContext dbContext,
    IImportProcessor processor,
    ImportRecovery recovery,
    ILogger<RetryImportJobCommandHandler> logger)
    : ICommandHandler<RetryImportJobCommand>, ICommandExhaustedHandler<RetryImportJobCommand>
{
    public async Task<Result> HandleAsync(RetryImportJobCommand command, CancellationToken cancellationToken = default)
    {
        var job = await dbContext.Jobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == command.ImportJobId, cancellationToken);

        // Both are ordinary outcomes rather than failures. The queue is at-least-once, and a job that
        // finished between the enqueue and the dispatch — the original hand-off ran first — has
        // nothing left to do. Failing here would retry the command five times over a job that is
        // already registered, and then record a failure that never happened.
        if (job is null)
        {
            logger.LogInformation("Import job {JobId} is gone; nothing to re-drive.", command.ImportJobId);
            return Result.Success();
        }

        if (job.State is not ImportJobState.Pending)
        {
            logger.LogInformation(
                "Import job {JobId} is {State} and no longer needs a re-drive.", job.Id, job.State);
            return Result.Success();
        }

        // The path replayed here was composed from a torrent's own name and read back out of the database,
        // possibly long after the download and possibly out of a restored or edited backup. The drive
        // confines it again before it reads anything, and says so on the job when it refuses.
        await processor.ProcessCompletedDownloadAsync(
            job.DownloadTaskId,
            job.IntentId,
            job.AttemptId,
            job.WorkId,
            job.TargetId,
            job.SourcePath,
            job.RequestedUnitIds,
            cancellationToken);
        return Result.Success();
    }

    public Task HandleExhaustedAsync(RetryImportJobCommand command, CancellationToken cancellationToken = default) =>
        recovery.GiveUpOnAttemptAsync(command.ImportJobId, cancellationToken);
}
