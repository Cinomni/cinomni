using System.Security.Cryptography;
using System.Text;
using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// What an administrator can do with an import that did not finish by itself: try it again, say what its
/// files are, or give it up. Always on the same job, so its history stays one story.
/// <para>
/// A request is checked and written down, with who asked, in one transaction, and then carried out by the
/// command worker, which runs every import: nothing else changes a job, so an action never meets a drive
/// half-way. Whoever carries it out checks again, because the job may have moved in between.
/// </para>
/// </summary>
public sealed class ImportActions(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ICommandQueue commandQueue,
    IEventBus eventBus,
    IAdminAudit audit,
    TargetResolution targetResolution,
    TimeProvider clock,
    ILogger<ImportActions> logger)
{
    private const string AuditSubject = "import";

    /// <summary>The history triggers of these actions; see <see cref="IsSuperseded"/>.</summary>
    private static readonly string[] ByHand =
        [ImportJob.RetriedByHand, ImportJob.RematchedByHand, ImportJob.DiscardedByHand];

    // -- asking ----------------------------------------------------------------------------------

    public async Task<Result> RequestRetryAsync(
        Guid jobId, Guid? actorId, CancellationToken cancellationToken = default)
    {
        var job = await ReadAsync(jobId, cancellationToken);
        if (job is null || !job.CanRetry)
        {
            return Result.Failure(WhyNot(job));
        }

        return await RequestAsync(
            new RetryImportByHandCommand(job.Id, clock.GetUtcNow()),
            $"retry-import-by-hand:{job.Id}:{job.UpdatedAt.UtcTicks}",
            new AdminAuditEntry(actorId, "import.retried", AuditSubject, job.Id.ToString(), Detail: job.ReasonCode),
            cancellationToken);
    }

    /// <param name="files">What each file named is. The others keep what was made of them.</param>
    public async Task<Result> RequestRematchAsync(
        Guid jobId, IReadOnlyList<RematchedFile> files, Guid? actorId, CancellationToken cancellationToken = default)
    {
        var job = await ReadAsync(jobId, cancellationToken);
        if (job is null || !job.CanRematch)
        {
            return Result.Failure(job is null || job.FilesDiscarded ? WhyNot(job) : ImportErrors.NothingToRematch);
        }

        var choice = await ReadChoiceAsync(job, files, cancellationToken);
        if (choice.IsFailure)
        {
            return Result.Failure(choice.Error);
        }

        return await RequestAsync(
            new RematchImportCommand(job.Id, files, clock.GetUtcNow()),
            $"rematch-import:{job.Id}:{job.UpdatedAt.UtcTicks}:{Digest(files)}",
            new AdminAuditEntry(
                actorId, "import.rematched", AuditSubject, job.Id.ToString(),
                Detail: $"files={files.Count}; units={files.Sum(f => f.UnitIds.Count)}"),
            cancellationToken);
    }

    public async Task<Result> RequestDiscardAsync(
        Guid jobId, bool deleteFiles, Guid? actorId, CancellationToken cancellationToken = default)
    {
        var job = await ReadAsync(jobId, cancellationToken);
        if (job is null || !job.CanDiscard)
        {
            return Result.Failure(WhyNot(job));
        }

        return await RequestAsync(
            new DiscardImportCommand(job.Id, deleteFiles, clock.GetUtcNow()),
            $"discard-import:{job.Id}:{job.UpdatedAt.UtcTicks}:{(deleteFiles ? "delete" : "keep")}",
            new AdminAuditEntry(
                actorId, "import.discarded", AuditSubject, job.Id.ToString(),
                Detail: deleteFiles ? "files=deleted" : "files=kept"),
            cancellationToken);
    }

    // -- carrying it out -------------------------------------------------------------------------

    public async Task ApplyAsync(RetryImportByHandCommand command, CancellationToken cancellationToken = default)
    {
        if (await TakeAsync(command.ImportJobId, command.RequestedAt, job => job.CanRetry, cancellationToken) is not { } job)
        {
            return;
        }

        var historyBefore = job.History.Count;
        job.RetryByHand(clock.GetUtcNow(), command.RequestedAt);
        await DriveAgainAsync(job, historyBefore, cancellationToken);
    }

    public async Task ApplyAsync(RematchImportCommand command, CancellationToken cancellationToken = default)
    {
        if (await TakeAsync(command.ImportJobId, command.RequestedAt, job => job.CanRematch, cancellationToken) is not { } job)
        {
            return;
        }

        var choice = await ReadChoiceAsync(job, command.Files, cancellationToken);
        if (choice.IsFailure)
        {
            logger.LogInformation("Import job {JobId} was not matched again: {Code}.", job.Id, choice.Error.Code);
            return;
        }

        var historyBefore = job.History.Count;
        job.RematchByHand(choice.Value, clock.GetUtcNow(), command.RequestedAt);
        await DriveAgainAsync(job, historyBefore, cancellationToken);
    }

    public async Task ApplyAsync(DiscardImportCommand command, CancellationToken cancellationToken = default)
    {
        if (await TakeAsync(command.ImportJobId, command.RequestedAt, job => job.CanDiscard, cancellationToken) is not { } job)
        {
            return;
        }

        // Only a job that was still being worked on has a goal waiting for it: one that had ended said so
        // when it did.
        var goalWaits = job.State is ImportJobState.Pending;
        var historyBefore = job.History.Count;
        job.DiscardByHand(command.DeleteFiles, clock.GetUtcNow(), command.RequestedAt);
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.History.AddRange(job.History.Skip(historyBefore));
            await dbContext.SaveChangesAsync(token);
            if (goalWaits)
            {
                var why = job.LastFailure!;
                await eventBus.PublishAsync(
                    new ImportFailed(job.Id, job.IntentId, job.AttemptId, why.Reason, why.Class.ToWire(), why.Code), token);
            }

            if (command.DeleteFiles)
            {
                await eventBus.PublishAsync(new ImportDiscarded(job.Id, job.DownloadTaskId), token);
            }
        }, cancellationToken);
    }

    // -- machinery -------------------------------------------------------------------------------

    private Task<ImportJob?> ReadAsync(Guid jobId, CancellationToken cancellationToken) =>
        dbContext.Jobs
            .AsNoTracking()
            .Include(j => j.Matches)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);

    private static Error WhyNot(ImportJob? job) => job switch
    {
        null => ImportErrors.NotFound,
        { FilesDiscarded: true } => ImportErrors.FilesDeleted,
        _ => ImportErrors.NotPossible(job.State),
    };

    /// <summary>Queues the action and records it as one write: neither exists without the other.</summary>
    private async Task<Result> RequestAsync<TCommand>(
        TCommand command, string idempotencyKey, AdminAuditEntry entry, CancellationToken cancellationToken)
        where TCommand : ICommand
    {
        await unitOfWork.ExecuteAsync(async token =>
        {
            // A second click on the same thing queues nothing, and there is nothing more to record either.
            if (await commandQueue.EnqueueAsync(command, idempotencyKey, token))
            {
                await audit.RecordAsync(entry, token);
            }
        }, cancellationToken);
        return Result.Success();
    }

    /// <summary>The job an action is for, or null when the action no longer applies to it.</summary>
    private async Task<ImportJob?> TakeAsync(
        Guid jobId, DateTimeOffset requestedAt, Func<ImportJob, bool> isPossible, CancellationToken cancellationToken)
    {
        // Commands share a scope: what an earlier one failed to save must not be written with this one.
        dbContext.ChangeTracker.Clear();
        var job = await dbContext.Jobs
            .Include(j => j.Matches)
            .Include(j => j.History)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is not null && !IsSuperseded(job, requestedAt) && isPossible(job))
        {
            return job;
        }

        logger.LogInformation("Import job {JobId} moved on before an administrator's action reached it.", jobId);
        return null;
    }

    /// <summary>
    /// Whether an administrator's action that was asked for at this moment or later is already on the job:
    /// this very one, delivered twice, or a later one that must not be undone. Their lines in the history
    /// say when they were asked for, so an earlier request carried out late is not mistaken for a later one.
    /// </summary>
    private static bool IsSuperseded(ImportJob job, DateTimeOffset requestedAt)
    {
        // The database keeps microseconds; the request carries the full tick.
        var asked = requestedAt.AddTicks(-(requestedAt.Ticks % (TimeSpan.TicksPerMillisecond / 1000)));
        return job.History.Any(line => ByHand.Contains(line.Trigger) && line.OccurredAt >= asked);
    }

    private async Task DriveAgainAsync(ImportJob job, int historyBefore, CancellationToken cancellationToken)
    {
        var line = job.History[^1].Seq;
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.History.AddRange(job.History.Skip(historyBefore));
            await dbContext.SaveChangesAsync(token);
            await commandQueue.EnqueueAsync(
                new RetryImportJobCommand(job.Id), $"retry-import-job:{job.Id}:hand:{line}", token);
        }, cancellationToken);
    }

    /// <summary>
    /// Checks what an administrator said the files are: files of this import that are not in the library yet,
    /// each one the film, or episodes of one season — which is all a file name can say.
    /// </summary>
    private async Task<Result<IReadOnlyDictionary<int, ChosenUnits>>> ReadChoiceAsync(
        ImportJob job, IReadOnlyList<RematchedFile> files, CancellationToken cancellationToken)
    {
        if (files.Count == 0)
        {
            return Refused(ImportErrors.NoFiles);
        }

        var open = job.Matches.Where(m => !m.IsSettled).Select(m => m.Seq).ToHashSet();
        if (files.Any(f => !open.Contains(f.Seq)) || files.Select(f => f.Seq).Distinct().Count() != files.Count)
        {
            return Refused(ImportErrors.UnknownFile);
        }

        var allUnits = files.SelectMany(f => f.UnitIds).ToList();
        if (files.Any(f => f.UnitIds.Count == 0))
        {
            return Refused(ImportErrors.InvalidUnits);
        }

        if (allUnits.Distinct().Count() != allUnits.Count)
        {
            return Refused(ImportErrors.RepeatedUnits);
        }

        if (await targetResolution.GetWorkAsync(job.WorkId, cancellationToken) is not { } work)
        {
            return Refused(ImportErrors.UnknownTitle);
        }

        var chosen = new Dictionary<int, ChosenUnits>(files.Count);
        foreach (var file in files)
        {
            if (work.Kind != WorkKind.Series)
            {
                if (file.UnitIds.Count != 1 || file.UnitIds[0] != job.WorkId)
                {
                    return Refused(ImportErrors.InvalidUnits);
                }

                chosen[file.Seq] = new ChosenUnits(file.UnitIds, null, []);
                continue;
            }

            var episodes = await targetResolution.FindEpisodesAsync(job.WorkId, file.UnitIds, cancellationToken);
            if (episodes.Count != file.UnitIds.Count || episodes.Select(e => e.SeasonNumber).Distinct().Count() != 1)
            {
                return Refused(ImportErrors.InvalidUnits);
            }

            chosen[file.Seq] = new ChosenUnits(
                [.. episodes.Select(e => e.Id.Value)], episodes[0].SeasonNumber, [.. episodes.Select(e => e.Number)]);
        }

        return Result<IReadOnlyDictionary<int, ChosenUnits>>.Success(chosen);
    }

    private static Result<IReadOnlyDictionary<int, ChosenUnits>> Refused(Error error) =>
        Result<IReadOnlyDictionary<int, ChosenUnits>>.Failure(error);

    /// <summary>A short name for one choice, so that a corrected one is not taken for a repeat of it.</summary>
    private static string Digest(IReadOnlyList<RematchedFile> files)
    {
        var text = string.Join(';', files.OrderBy(f => f.Seq).Select(f => $"{f.Seq}={string.Join(',', f.UnitIds.Order())}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }
}
