using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Gives a <see cref="ImportJobState.Pending"/> job its next try. Import's reaction to
/// <c>DownloadCompleted</c> is keyed by the download, and the command queue drops a repeat of a spent key,
/// so the event that opened a job cannot drive it a second time: everything after that first try starts
/// here.
/// <list type="bullet">
///   <item><description>
///     <see cref="RedriveDueAsync"/>, a scheduled job, tries what has waited long enough: a disk that was
///     full or away, an analyser that did not run, a file that could not be linked;
///   </description></item>
///   <item><description>
///     <see cref="RecoverAsync"/>, at start, tries at once what the last stop may have cut short;
///   </description></item>
///   <item><description>
///     <see cref="GiveUpOnAttemptAsync"/> is told when the queue has given up on a command, so the job is
///     put off instead of being left behind.
///   </description></item>
/// </list>
/// <para>
/// The queued command is the hand-off, not the work. Scanning, hardlinking and probing are out-of-process
/// side effects that must be retryable: this only records the decision to try again and lets the ordinary
/// command worker carry it out. A job that has spent its tries is parked for a person instead of being
/// tried for the life of the installation, and its goal is told.
/// </para>
/// </summary>
public sealed class ImportRecovery(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ICommandQueue commandQueue,
    InterruptedReplacements interrupted,
    IEventBus eventBus,
    TimeProvider clock,
    ILogger<ImportRecovery> logger)
{
    /// <summary>
    /// How many stranded jobs one pass will pick up. A backlog is not lost — the next pass takes the next
    /// batch, oldest first — and startup must not grow without limit with the size of it.
    /// </summary>
    private const int MaxJobsPerPass = 200;

    /// <summary>
    /// Queues a re-drive for every job the last stop may have cut short and returns how many were queued.
    /// One that was only waiting — for a disk, a mount, the analyser — is not counted as cut short: it is
    /// looked at again with the next round of <see cref="RedriveDueAsync"/>, since whoever restarted may
    /// well have fixed what it waits for.
    /// <para>
    /// Safe to run twice: each pass claims its own attempt, so a repeat inside one process queues a
    /// genuinely new attempt rather than a silent duplicate, and the drive itself is idempotent — a file
    /// that already verified is skipped instead of being linked again.
    /// </para>
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        // Ids under a predicate, oldest first: an installation that accumulated stranded pack jobs
        // must not pull every match and history row it owns into memory to decide what to re-drive.
        var stranded = await dbContext.Jobs
            .AsNoTracking()
            .Where(j => j.State == ImportJobState.Pending)
            .Where(j => !j.Matches.Any() || j.Matches.Any(m => !ImportFileMatch.SettledStates.Contains(m.State)))
            .OrderBy(j => j.CreatedAt)
            .Select(j => j.Id)
            .Take(MaxJobsPerPass)
            .ToListAsync(cancellationToken);

        var queued = 0;
        var parked = 0;
        foreach (var id in stranded)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var job = await LoadAsync(id, cancellationToken);
            if (job is null || job.State is not ImportJobState.Pending)
            {
                continue; // it moved on while we were working through the list
            }

            if (job.IsWaitingForStorageOrTools)
            {
                job.LookAgainNow(clock.GetUtcNow());
                await SaveAsync(job, job.History.Count, cancellationToken);
                continue;
            }

            if (job.IsRecoveryExhausted)
            {
                await ParkAsync(job, cancellationToken);
                parked += 1;
                continue;
            }

            if (await QueueRetryAsync(job, cancellationToken))
            {
                queued += 1;
            }
        }

        if (queued > 0 || parked > 0)
        {
            logger.LogInformation(
                "Import recovery queued {QueuedCount} of {StrandedCount} pending job(s) for a re-drive "
                + "and parked {ParkedCount} that had spent their attempts.",
                queued,
                stranded.Count,
                parked);
        }

        return queued;
    }

    /// <summary>
    /// Queues every Pending job whose time has come and returns how many were queued. That includes a job
    /// whose worker disappeared without a word: being handed out only pushes its time ahead.
    /// </summary>
    public async Task<int> RedriveDueAsync(CancellationToken cancellationToken = default)
    {
        StartClean();
        await interrupted.PutBackAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var due = await dbContext.Jobs
            .AsNoTracking()
            .Where(j => j.State == ImportJobState.Pending && (j.NextAttemptAt == null || j.NextAttemptAt <= now))
            .OrderBy(j => j.NextAttemptAt)
            .Select(j => j.Id)
            .Take(MaxJobsPerPass)
            .ToListAsync(cancellationToken);

        var queued = 0;
        foreach (var id in due)
        {
            var job = await LoadAsync(id, cancellationToken);
            if (job is null || job.State is not ImportJobState.Pending || job.NextAttemptAt > now)
            {
                continue;
            }

            // The time it was due tells one try from the next, and taking the job moves it: two rounds
            // cannot hand out the same try.
            var turn = (job.NextAttemptAt ?? job.UpdatedAt).UtcTicks;
            job.HandOut(now);
            await unitOfWork.ExecuteAsync(async token =>
            {
                await dbContext.SaveChangesAsync(token);
                await commandQueue.EnqueueAsync(
                    new RetryImportJobCommand(job.Id), $"retry-import-job:{job.Id}:due:{turn}", token);
            }, cancellationToken);
            queued += 1;
        }

        return queued;
    }

    /// <summary>
    /// ⇠ the command queue, once a try of an import has failed as often as a command may. The job is put
    /// off, or parked when that has now happened too often. No-op for one that finished after all.
    /// </summary>
    public async Task GiveUpOnAttemptAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        StartClean();
        var job = await LoadAsync(jobId, cancellationToken);
        if (job is null || job.State is not ImportJobState.Pending)
        {
            return;
        }

        await GiveUpOnAttemptAsync(job, cancellationToken);
    }

    /// <summary>
    /// The same for the command that opens the job, which may have failed before it did. The job is then
    /// opened here, so that there is something to show and to try again.
    /// </summary>
    public async Task GiveUpOnAttemptAsync(ProcessCompletedDownloadCommand command, CancellationToken cancellationToken = default)
    {
        StartClean();
        var job = await dbContext.Jobs
            .Include(j => j.History)
            .FirstOrDefaultAsync(j => j.DownloadTaskId == command.DownloadTaskId, cancellationToken);
        if (job is null)
        {
            job = ImportJob.Create(
                command.DownloadTaskId, command.IntentId, command.AttemptId, command.WorkId, command.TargetId,
                command.ContentPath, clock.GetUtcNow(), command.UnitIds);
            await unitOfWork.ExecuteAsync(async token =>
            {
                dbContext.Jobs.Add(job);
                await dbContext.SaveChangesAsync(token);
                await eventBus.PublishAsync(new ImportRequested(job.Id, job.DownloadTaskId), token);
            }, cancellationToken);
        }

        if (job.State is ImportJobState.Pending)
        {
            await GiveUpOnAttemptAsync(job, cancellationToken);
        }
    }

    private async Task GiveUpOnAttemptAsync(ImportJob job, CancellationToken cancellationToken)
    {
        var historyBefore = job.History.Count;
        job.FailUnexpectedly("The import kept failing for a reason that is only in the log.", clock.GetUtcNow());
        if (job.IsRecoveryExhausted)
        {
            await ParkAsync(job, job.LastFailure!, historyBefore, cancellationToken);
            return;
        }

        logger.LogWarning(
            "Import job {JobId} failed unexpectedly for the {Attempt} time and tries again at {NextAttemptAt}.",
            job.Id, job.RecoveryAttempts, job.NextAttemptAt);
        await SaveAsync(job, historyBefore, cancellationToken);
    }

    /// <summary>
    /// Commands share a scope: what an earlier one failed to save is still tracked, and would be written
    /// with the next save.
    /// </summary>
    private void StartClean() => dbContext.ChangeTracker.Clear();

    private Task<ImportJob?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Jobs.Include(j => j.History).FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

    private Task ParkAsync(ImportJob job, CancellationToken cancellationToken) => ParkAsync(
        job,
        new Failure(
            job.ReasonCode is null
                ? $"The import was cut short {job.RecoveryAttempts} times and never finished."
                : $"The import was cut short {job.RecoveryAttempts} times without landing everything. {job.Reason}",
            FailureClass.Environment,
            job.ReasonCode ?? ImportReasons.InterruptedTooOften),
        job.History.Count,
        cancellationToken);

    /// <summary>
    /// Stops re-driving a job that has spent its attempts, leaves it where a person will find it, and tells
    /// its goal: a goal that waits for an import nobody is going to run waits for good.
    /// </summary>
    private async Task ParkAsync(ImportJob job, Failure why, int historyBefore, CancellationToken cancellationToken)
    {
        job.ExhaustRecovery(why, clock.GetUtcNow());

        logger.LogWarning(
            "Import job {JobId} has spent its {Attempts} attempts ({Code}) and now waits for an administrator; "
            + "it will not be tried again on its own.",
            job.Id,
            job.RecoveryAttempts,
            why.Code);

        await SaveAsync(
            job,
            historyBefore,
            cancellationToken,
            new ImportFailed(job.Id, job.IntentId, job.AttemptId, why.Reason, why.Class.ToWire(), why.Code));
    }

    /// <summary>
    /// Claims one attempt and queues its command in a single transaction. The attempt is claimed first
    /// because the command's idempotency key is built from the history line it writes, and they are written
    /// together so that a crash between the two cannot leave a command carrying a number the next pass
    /// would reuse — and the queue would then drop.
    /// </summary>
    private async Task<bool> QueueRetryAsync(ImportJob job, CancellationToken cancellationToken)
    {
        var historyBefore = job.History.Count;
        var attempt = job.BeginRecovery(clock.GetUtcNow());
        var line = job.History[^1].Seq;
        var accepted = false;

        await unitOfWork.ExecuteAsync(async token =>
        {
            // Children reached through the tracked aggregate's navigations carry client-assigned keys,
            // so EF would mis-track them as Modified — add them to their set explicitly.
            dbContext.History.AddRange(job.History.Skip(historyBefore));
            await dbContext.SaveChangesAsync(token);
            accepted = await commandQueue.EnqueueAsync(
                new RetryImportJobCommand(job.Id),
                idempotencyKey: $"retry-import-job:{job.Id}:restart:{line}",
                token);
        }, cancellationToken);

        if (!accepted)
        {
            // Never silent: a dropped command writes nothing and fails nothing, so this line is the only
            // trace it leaves.
            logger.LogInformation(
                "Import job {JobId} attempt {Attempt} was already queued for a re-drive.", job.Id, attempt);
        }

        return accepted;
    }

    private Task SaveAsync(
        ImportJob job, int historyBefore, CancellationToken cancellationToken, IDomainEvent? domainEvent = null) =>
        unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.History.AddRange(job.History.Skip(historyBefore));
            await dbContext.SaveChangesAsync(token);
            if (domainEvent is not null)
            {
                await eventBus.PublishAsync(domainEvent, token);
            }
        }, cancellationToken);
}
