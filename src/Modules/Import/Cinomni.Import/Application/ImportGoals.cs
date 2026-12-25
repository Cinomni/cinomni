using Cinomni.Downloads.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Whether somebody still waits for an import. The goal behind a download can end while the download, or
/// its import, is still under way: another release got there first, the attempt was given up, the title
/// was removed. Landing its files then would put a second copy, or an unwanted one, in the library.
/// </summary>
/// <remarks>
/// The answer comes from what Acquisition published, kept here, and never from asking Acquisition: it
/// reads this module, and the two must not depend on each other both ways.
/// </remarks>
public sealed class ImportGoals(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    TimeProvider clock,
    ILogger<ImportGoals> logger,
    IDownloadQuery? downloads = null)
{
    internal const string MovedOn = "The goal this download was for no longer waits for it, so nothing was imported.";

    /// <summary>
    /// Whether nobody waits for <paramref name="job"/> any more. Never true of one an administrator asked
    /// for, nor of one whose download serves another goal that still does.
    /// </summary>
    public async Task<bool> HaveMovedOnAsync(ImportJob job, CancellationToken cancellationToken = default)
    {
        if (job.DrivenByHand
            || !await dbContext.StoodDownAttempts.AnyAsync(a => a.AttemptId == job.AttemptId, cancellationToken))
        {
            return false;
        }

        return !await AnotherGoalWaitsAsync(job, cancellationToken);
    }

    /// <summary>
    /// Records that an attempt is over and stops the imports that were waiting to be tried for it. One that
    /// already landed is left alone: its files are in the library.
    /// </summary>
    /// <param name="attemptId">Null on a payload from before it was sent: the goal's own jobs up to <paramref name="at"/> are meant.</param>
    public async Task StandDownAsync(
        Guid intentId, Guid? attemptId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        // Commands share a scope: what an earlier one failed to save must not be written with this one.
        dbContext.ChangeTracker.Clear();
        var jobs = await dbContext.Jobs
            .Include(j => j.History)
            .Where(j => attemptId != null
                ? j.AttemptId == attemptId
                : j.IntentId == intentId && j.CreatedAt <= at)
            .ToListAsync(cancellationToken);

        await RememberAsync(
            intentId, attemptId is { } known ? [known] : [.. jobs.Select(j => j.AttemptId)], at, cancellationToken);

        foreach (var job in jobs.Where(j => j.State is ImportJobState.Pending))
        {
            if (!await HaveMovedOnAsync(job, cancellationToken))
            {
                continue;
            }

            var historyBefore = job.History.Count;
            job.StandDown(MovedOn, clock.GetUtcNow());
            await unitOfWork.ExecuteAsync(async token =>
            {
                dbContext.History.AddRange(job.History.Skip(historyBefore));
                await dbContext.SaveChangesAsync(token);
            }, cancellationToken);
            logger.LogInformation("Import job {JobId} stopped: its goal no longer waits for it.", job.Id);
        }
    }

    /// <summary>Forgets the attempts that ended too long ago to matter.</summary>
    public Task ForgetOldAttemptsAsync(CancellationToken cancellationToken = default)
    {
        var oldest = clock.GetUtcNow() - StoodDownAttempt.KeptFor;
        return unitOfWork.ExecuteAsync(
            token => dbContext.StoodDownAttempts.Where(a => a.At < oldest).ExecuteDeleteAsync(token), cancellationToken);
    }

    private async Task RememberAsync(
        Guid intentId, IReadOnlyCollection<Guid> attemptIds, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var known = await dbContext.StoodDownAttempts
            .Where(a => attemptIds.Contains(a.AttemptId))
            .Select(a => a.AttemptId)
            .ToListAsync(cancellationToken);
        var ended = attemptIds.Distinct().Where(id => id != Guid.Empty && !known.Contains(id)).ToList();
        if (ended.Count == 0)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.StoodDownAttempts.AddRange(
                ended.Select(id => new StoodDownAttempt { AttemptId = id, IntentId = intentId, At = at }));
            await dbContext.SaveChangesAsync(token);
        }, cancellationToken);
    }

    /// <summary>
    /// Whether the same download serves a goal other than the job's own that has not ended: one torrent
    /// can be the answer to several, and only one job is opened for it.
    /// </summary>
    private async Task<bool> AnotherGoalWaitsAsync(ImportJob job, CancellationToken cancellationToken)
    {
        if (downloads is null
            || await downloads.GetAsync(new DownloadTaskId(job.DownloadTaskId), cancellationToken) is not { } download)
        {
            return false;
        }

        var others = download.Task.IntentIds.Where(id => id != job.IntentId).ToList();
        if (others.Count == 0)
        {
            return false;
        }

        // A goal may have ended an earlier attempt and still be waiting for this one, so what counts is
        // whether the attempt that ended is one this very download was serving.
        var ended = await dbContext.StoodDownAttempts
            .Where(a => others.Contains(a.IntentId))
            .ToListAsync(cancellationToken);
        var servedHere = (await downloads.FindByAttemptsAsync([.. ended.Select(a => a.AttemptId)], cancellationToken))
            .Where(d => d.DownloadTaskId == job.DownloadTaskId)
            .Select(d => d.AttemptId)
            .ToHashSet();
        var endedHere = ended.Where(a => servedHere.Contains(a.AttemptId)).Select(a => a.IntentId).ToHashSet();
        return others.Any(id => !endedHere.Contains(id));
    }
}
