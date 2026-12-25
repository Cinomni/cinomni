using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Persistence;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Acquisition.Application;

/// <summary>
/// The periodic look at every goal in progress. It does the two things no event does: asks for the
/// search a failed goal was waiting for once its time comes, and moves on a goal that says it is
/// downloading or importing while nobody is working on it — a report that was lost, a command that gave
/// up, a task that is gone. Without it such a goal waits for an event that is never coming.
/// <para>
/// A goal is only moved after <see cref="GoalRetry.UnattendedLimit"/> consecutive looks agree, because the
/// ordinary report may simply still be in the queue.
/// </para>
/// </summary>
/// <remarks>
/// Downloads and Import are asked through their published queries. Without them — a composition that has
/// only this module — goals in progress are left alone and only the searches are asked for.
/// </remarks>
public sealed class GoalSupervisor(
    AcquisitionDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    IAcquisitionCommands goals,
    TimeProvider clock,
    ILogger<GoalSupervisor> logger,
    IDownloadQuery? downloads = null,
    IImportQuery? imports = null)
{
    /// <summary>Searches asked for per look, so a season that failed at once does not search at once.</summary>
    internal const int MaxSearchesPerLook = 50;

    public async Task SuperviseAsync(CancellationToken cancellationToken = default)
    {
        await RequestDueSearchesAsync(cancellationToken);
        if (downloads is not null && imports is not null)
        {
            await MoveUnattendedGoalsAsync(downloads, imports, cancellationToken);
        }
    }

    private async Task RequestDueSearchesAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = await dbContext.Intents
            .AsNoTracking()
            .Where(i => i.State == IntentState.Searching && i.NextActionAt != null && i.NextActionAt <= now)
            .OrderBy(i => i.NextActionAt)
            .Take(MaxSearchesPerLook)
            .Select(i => new { i.Id, i.TargetId, i.NextActionAt })
            .ToListAsync(cancellationToken);

        foreach (var goal in due)
        {
            await unitOfWork.ExecuteAsync(async token =>
            {
                // Taken under the time that was read: a goal that moved meanwhile is no longer due, and a
                // second look cannot ask twice. From here on the goal waits for the ordinary sweep, so a
                // search that finds nothing does not turn into one a minute.
                var taken = await dbContext.Intents
                    .Where(i => i.Id == goal.Id && i.State == IntentState.Searching && i.NextActionAt == goal.NextActionAt)
                    .ExecuteUpdateAsync(set => set.SetProperty(i => i.NextActionAt, (DateTimeOffset?)null), token);
                if (taken > 0)
                {
                    await eventBus.PublishAsync(
                        new AcquisitionSearchDue(goal.Id, goal.TargetId, goal.NextActionAt!.Value), token);
                }
            }, cancellationToken);
        }
    }

    private async Task MoveUnattendedGoalsAsync(
        IDownloadQuery downloadQuery, IImportQuery importQuery, CancellationToken cancellationToken)
    {
        var inProgress = await dbContext.Intents
            .AsNoTracking()
            .Where(i => i.State == IntentState.Downloading || i.State == IntentState.Importing)
            .Select(i => new
            {
                i.Id,
                i.State,
                i.UnattendedChecks,
                AttemptId = i.Attempts.OrderByDescending(a => a.Ordinal).Select(a => a.Id).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        if (inProgress.Count == 0)
        {
            return;
        }

        var downloadOf = (await downloadQuery.FindByAttemptsAsync(
                inProgress.Select(g => g.AttemptId).Distinct().ToList(), cancellationToken))
            .ToDictionary(d => d.AttemptId);
        var importOf = (await importQuery.FindByDownloadsAsync(
                downloadOf.Values.Select(d => d.DownloadTaskId).OfType<Guid>().Distinct().ToList(), cancellationToken))
            .ToDictionary(i => i.DownloadTaskId);

        foreach (var goal in inProgress)
        {
            var download = downloadOf.GetValueOrDefault(goal.AttemptId);
            var import = download?.DownloadTaskId is { } taskId ? importOf.GetValueOrDefault(taskId) : null;
            var verdict = GoalSupervision.Judge(goal.State, download, import);

            var checks = verdict is GoalVerdict.Attended ? 0 : goal.UnattendedChecks + 1;
            if (checks < GoalRetry.UnattendedLimit)
            {
                await RecordChecksAsync(goal.Id, goal.State, goal.UnattendedChecks, checks, cancellationToken);
                continue;
            }

            logger.LogWarning(
                "Nobody has been working on goal {IntentId} ({State}) for {Checks} checks; moving it on: {Verdict}.",
                goal.Id, goal.State, checks, verdict.GetType().Name);
            try
            {
                await MoveOnAsync(goal.Id, goal.State, goal.AttemptId, verdict, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One goal that cannot be moved must not leave the rest unattended. It is tried again on
                // the next look, because its count was not touched.
                logger.LogError(exception, "Goal {IntentId} could not be moved on; the next look tries again.", goal.Id);
            }
        }
    }

    private async Task RecordChecksAsync(
        Guid intentId, IntentState state, int before, int after, CancellationToken cancellationToken)
    {
        if (before == after)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(
            async token => await dbContext.Intents
                .Where(i => i.Id == intentId && i.State == state)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.UnattendedChecks, after), token),
            cancellationToken);
    }

    private Task MoveOnAsync(
        Guid intentId, IntentState state, Guid attemptId, GoalVerdict verdict, CancellationToken cancellationToken) =>
        verdict switch
        {
            GoalVerdict.Downloaded => goals.MarkDownloadCompletedAsync(intentId, attemptId, cancellationToken),
            GoalVerdict.Imported imported =>
                goals.MarkImportedAsync(intentId, attemptId, imported.AssetId, cancellationToken),
            GoalVerdict.Over { Failure: var failure } when state == IntentState.Importing =>
                goals.MarkImportFailedAsync(
                    intentId, failure.Reason, failure.Class, failure.Code, attemptId, cancellationToken),
            GoalVerdict.Over { Failure: var failure } =>
                goals.MarkDownloadFailedAsync(
                    intentId, failure.Reason, failure.Class, failure.Code, attemptId, cancellationToken),
            _ => Task.CompletedTask,
        };
}
