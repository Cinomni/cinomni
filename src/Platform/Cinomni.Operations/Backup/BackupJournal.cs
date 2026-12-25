using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Operations.Backup;

/// <summary>The last run this installation attempted, as the backup worker needs to see it.</summary>
/// <param name="StartedAt">When that attempt began.</param>
/// <param name="Outcome">One of <see cref="BackupRunOutcome"/>.</param>
public sealed record BackupRunSummary(DateTimeOffset StartedAt, string Outcome);

/// <summary>
/// Writes what became of each backup run into <c>operations.backup_run</c>.
/// <para>
/// Every write here is <b>best effort</b>, and that is a deliberate ordering decision rather than
/// sloppiness: the dump on disk is the artefact, this row is how it is found later. A run must never be
/// reported as failed because its bookkeeping could not be written — and the bookkeeping genuinely can
/// be unavailable, because <c>backup create</c> runs before the migrate sequence so that
/// <c>backup check</c> can see an empty database. A failed write is logged with its reason and the
/// entity is detached, so a broken row can never ride along on somebody else's later save.
/// </para>
/// <para>
/// Each write is its own short transaction, taken after the external effect it describes rather than
/// around it: a run holds no unit of work while a child process writes gigabytes.
/// </para>
/// </summary>
public sealed class BackupJournal(OperationsDbContext dbContext, ILogger<BackupJournal> logger)
{
    /// <summary>How much of a failure reason is kept — the column's width, and the runner already truncates.</summary>
    private const int MaxReasonLength = 500;

    /// <summary>
    /// Opens a run. Returns the row when it was written, or <c>null</c> when the journal is unavailable,
    /// in which case the run proceeds unrecorded.
    /// </summary>
    public async Task<BackupRun?> BeginAsync(
        string triggeredBy,
        DateTimeOffset startedAt,
        Guid? actorId = null,
        CancellationToken cancellationToken = default)
    {
        var run = new BackupRun
        {
            Id = Uuid7.New(startedAt),
            TriggeredBy = triggeredBy,
            TriggeredByUserId = actorId,
            Outcome = BackupRunOutcome.Running,
            StartedAt = startedAt,
        };

        return await WriteAsync(run, "open a backup run", cancellationToken) ? run : null;
    }

    /// <summary>Closes a run that produced a backup.</summary>
    public Task CompleteAsync(
        BackupRun? run,
        string stamp,
        BackupManifest manifest,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (run is null)
        {
            return Task.CompletedTask;
        }

        run.Outcome = BackupRunOutcome.Succeeded;
        run.CompletedAt = completedAt;
        run.Stamp = stamp;
        run.DumpSizeBytes = manifest.DumpSizeBytes;
        run.DumpSha256 = manifest.DumpSha256;
        run.Reason = null;

        return WriteAsync(run, "close a backup run", cancellationToken);
    }

    /// <summary>Closes a run that produced nothing, keeping the reason it did not.</summary>
    public Task FailAsync(
        BackupRun? run,
        string outcome,
        Error error,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default)
    {
        if (run is null)
        {
            return Task.CompletedTask;
        }

        run.Outcome = outcome;
        run.CompletedAt = completedAt;
        run.Reason = Reason(error);

        return WriteAsync(run, "close a backup run", cancellationToken);
    }

    /// <summary>
    /// Records a run that never started because another one held the advisory lock. Written as a
    /// complete row rather than a <c>Running</c> one: nothing is under way, and the point of the row is
    /// that a tick which produced no backup is not mistaken for one that did.
    /// </summary>
    public Task RecordSkippedAsync(
        string triggeredBy,
        Error error,
        DateTimeOffset at,
        Guid? actorId = null,
        CancellationToken cancellationToken = default) =>
        WriteAsync(
            new BackupRun
            {
                Id = Uuid7.New(at),
                TriggeredBy = triggeredBy,
                TriggeredByUserId = actorId,
                Outcome = BackupRunOutcome.Skipped,
                StartedAt = at,
                CompletedAt = at,
                Reason = Reason(error),
            },
            "record a skipped backup run",
            cancellationToken);

    /// <summary>
    /// Closes runs left <c>Running</c> by a crash. Only ever called by a run that <b>holds</b> the
    /// advisory lock, which is what makes it safe: no other run can be writing to those rows.
    /// </summary>
    public async Task<int> CloseAbandonedAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.BackupRuns
                .Where(run => run.Outcome == BackupRunOutcome.Running)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(run => run.Outcome, BackupRunOutcome.Interrupted)
                        .SetProperty(run => run.CompletedAt, now)
                        .SetProperty(
                            run => run.Reason,
                            "The run did not finish; a later run found it open and closed it."),
                    cancellationToken);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "close abandoned backup runs");
            return 0;
        }
    }

    /// <summary>
    /// The most recent attempt, or <c>null</c> when this installation has never run one — and also when
    /// the journal cannot be read, which is indistinguishable from here. The worker keeps a floor of its
    /// own precisely because those two answers look alike: see <see cref="BackupHostedService"/>.
    /// </summary>
    public async Task<BackupRunSummary?> ReadLastRunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.BackupRuns
                .AsNoTracking()
                .OrderByDescending(run => run.StartedAt)
                .Select(run => new BackupRunSummary(run.StartedAt, run.Outcome))
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "read the last backup run");
            return null;
        }
    }

    /// <summary>
    /// The size of the newest dump this installation produced, or <c>null</c> when there is none or the
    /// journal cannot be read. An estimate of what the next one will take.
    /// </summary>
    public async Task<long?> ReadLastDumpSizeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.BackupRuns
                .AsNoTracking()
                .Where(run => run.Outcome == BackupRunOutcome.Succeeded && run.DumpSizeBytes != null)
                .OrderByDescending(run => run.StartedAt)
                .Select(run => run.DumpSizeBytes)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "read the last dump size");
            return null;
        }
    }

    /// <summary>
    /// What this installation can prove it made, or <see cref="BackupEvidence.None"/> when the journal cannot be
    /// read: without a record nothing in the folder is known to be its own.
    /// </summary>
    public async Task<BackupEvidence> ReadEvidenceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // A skipped run wrote nothing, so its name says nothing about a file.
            var runs = await dbContext.BackupRuns
                .AsNoTracking()
                .Where(run => run.Outcome != BackupRunOutcome.Skipped)
                .Select(run => new { run.StartedAt, run.Outcome, run.Stamp, run.DumpSha256 })
                .ToListAsync(cancellationToken);

            return new BackupEvidence(
                runs.Where(run => run is { Outcome: BackupRunOutcome.Succeeded, Stamp: not null, DumpSha256: not null })
                    .Select(run => new BackupFingerprint(run.Stamp!, run.DumpSha256!))
                    .ToHashSet(),
                runs.Where(run => run.Outcome is BackupRunOutcome.Running or BackupRunOutcome.Interrupted)
                    .Select(run => BackupStore.StampFor(run.StartedAt))
                    .ToHashSet(StringComparer.Ordinal),
                runs.Where(run => run.Outcome == BackupRunOutcome.Failed)
                    .Select(run => BackupStore.StampFor(run.StartedAt))
                    .ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "read which backups were made here");
            return BackupEvidence.None;
        }
    }

    /// <summary>
    /// The newest runs, how the last ones ended and what the last check of each set found, or <c>null</c> when
    /// the journal cannot be read. Never an empty history in that case: "nothing is recorded" and "the record
    /// cannot be read" lead to different things being said about a backup.
    /// </summary>
    public async Task<BackupHistory?> ReadHistoryAsync(int recentRuns, CancellationToken cancellationToken = default)
    {
        try
        {
            return new BackupHistory(
                await dbContext.BackupRuns
                    .AsNoTracking()
                    .OrderByDescending(run => run.StartedAt)
                    .Take(recentRuns)
                    .ToListAsync(cancellationToken),
                await LastRunAsync([BackupRunOutcome.Succeeded], cancellationToken),
                await LastRunAsync([BackupRunOutcome.Failed, BackupRunOutcome.Interrupted], cancellationToken),
                await dbContext.BackupVerifications
                    .AsNoTracking()
                    .ToDictionaryAsync(row => row.Stamp, StringComparer.Ordinal, cancellationToken));
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "read the record of backups and checks");
            return null;
        }
    }

    private Task<BackupRun?> LastRunAsync(string[] outcomes, CancellationToken cancellationToken) =>
        dbContext.BackupRuns
            .AsNoTracking()
            .Where(run => outcomes.Contains(run.Outcome))
            .OrderByDescending(run => run.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Keeps the result of the latest check of a set, replacing the one before it. Returns whether it was
    /// written: a check whose result cannot be stored is still reported to the person who asked for it.
    /// </summary>
    public async Task<bool> RecordVerificationAsync(
        string stamp,
        string outcome,
        string? reasonCode,
        Guid? actorId,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var existing = await dbContext.BackupVerifications.FindAsync([stamp], cancellationToken);
            if (existing is null)
            {
                dbContext.BackupVerifications.Add(new BackupVerification
                {
                    Stamp = stamp,
                    VerifiedAt = at,
                    VerifiedBy = actorId,
                    Outcome = outcome,
                    Reason = reasonCode,
                });
            }
            else
            {
                existing.VerifiedAt = at;
                existing.VerifiedBy = actorId;
                existing.Outcome = outcome;
                existing.Reason = reasonCode;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            dbContext.ChangeTracker.Clear();
            Report(exception, "record a backup verification");
            return false;
        }
    }

    /// <summary>Forgets the checks of sets that no longer exist, so the table never outgrows the sets kept.</summary>
    public async Task PruneVerificationsAsync(IReadOnlyCollection<string> keepStamps, CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.BackupVerifications
                .Where(row => !keepStamps.Contains(row.Stamp))
                .ExecuteDeleteAsync(cancellationToken);
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            Report(exception, "prune the backup verifications");
        }
    }

    private static string Reason(Error error)
    {
        var reason = $"[{error.Code}] {error.Message}";
        return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
    }

    private async Task<bool> WriteAsync(BackupRun run, string what, CancellationToken cancellationToken)
    {
        try
        {
            if (dbContext.Entry(run).State == EntityState.Detached)
            {
                dbContext.BackupRuns.Add(run);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsUnavailable(exception))
        {
            // Detach it, or the failed insert is retried by the next unrelated save on this scope.
            dbContext.Entry(run).State = EntityState.Detached;
            Report(exception, what);
            return false;
        }
    }

    private static bool IsUnavailable(Exception exception) =>
        exception is DbUpdateException or Npgsql.NpgsqlException or InvalidOperationException;

    private void Report(Exception exception, string what) =>
        logger.LogWarning(
            exception,
            "Could not {What}: the backup itself is unaffected, but this run will not appear in "
            + "operations.backup_run.",
            what);
}
