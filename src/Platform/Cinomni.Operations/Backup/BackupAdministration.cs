using System.Text.RegularExpressions;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;

namespace Cinomni.Operations.Backup;

/// <summary>The newest run that wrote a set. It says the set was taken, not that it is good: see <see cref="BackupNewestView"/>.</summary>
public sealed record BackupSuccessView(string? Stamp, DateTimeOffset At, long? SizeBytes, double AgeSeconds);

/// <summary>
/// The newest backup that did not, with what to do about it.
/// </summary>
/// <param name="At">When the attempt began.</param>
/// <param name="ReasonCode">The error code. Never the message: a message can name a path.</param>
/// <param name="NextAction">What the administrator should do, in a sentence.</param>
/// <param name="RecoveredSince">Whether a backup has succeeded after it.</param>
public sealed record BackupFailureView(DateTimeOffset At, string ReasonCode, string NextAction, bool RecoveredSince);

/// <summary>One attempt, as the recent-runs list shows it.</summary>
/// <param name="SetPresent">
/// Whether the set it made is still in the folder: retention removes old ones. <c>null</c> when it made none, or
/// when the folder cannot be read.
/// </param>
public sealed record BackupRunView(
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Trigger,
    string Outcome,
    string? Stamp,
    long? SizeBytes,
    string? ReasonCode,
    bool? SetPresent);

/// <summary>What the last check of a set found.</summary>
/// <param name="State"><c>never</c>, <c>verified</c>, <c>failed</c>, or <c>unknown</c> when the record of checks cannot be read.</param>
public sealed record BackupVerificationView(string State, DateTimeOffset? At, Guid? By, string? ReasonCode);

/// <summary>One backup set: its name, size and what its last check found.</summary>
public sealed record BackupSetView(string Name, DateTimeOffset CreatedAt, long SizeBytes, BackupVerificationView Verification);

/// <summary>Everything the backup card shows.</summary>
/// <param name="Newest">The newest backup and what is known about it: the one answer every screen and report gives.</param>
/// <param name="LastVerified">The newest set still there whose last check was good, which need not be the newest set.</param>
/// <param name="Restoration">
/// Always <c>unknown</c>: a restore is done with the application stopped and replaces the database that could
/// have remembered it, so this installation cannot know whether one was ever done.
/// </param>
/// <param name="SetsAvailable">Whether the backup folder could be read. When not, <paramref name="Sets"/> is empty and means nothing.</param>
/// <param name="HistoryAvailable">Whether the record of runs and checks could be read. When not, what depends on it is empty.</param>
public sealed record BackupStatusView(
    bool Enabled,
    bool Running,
    double IntervalSeconds,
    int KeepCount,
    DateTimeOffset? NextDueAt,
    BackupNewestView Newest,
    BackupVerifiedView? LastVerified,
    string Restoration,
    BackupSuccessView? LastSuccess,
    BackupFailureView? LastFailure,
    IReadOnlyList<BackupRunView> RecentRuns,
    IReadOnlyList<BackupSetView> Sets,
    bool SetsAvailable,
    bool HistoryAvailable);

/// <summary>The result of checking one set.</summary>
public sealed record BackupVerifyView(string Name, string State, DateTimeOffset At, string? ReasonCode, string? NextAction);

/// <summary>What to do about each reason a backup can fail. The codes are the contract.</summary>
public static partial class BackupAdvice
{
    public const string InterruptedCode = "backup.interrupted";
    public const string UnknownCode = "backup.failed";

    /// <summary>The newest recorded set is not in the backup folder.</summary>
    public const string SetMissingCode = "backup.set_missing";

    /// <summary>The newest set failed its last check; the check's own code says how.</summary>
    public const string CheckFailedCode = "backup.check_failed";

    public const string FolderUnreadableCode = "backup.folder_unreadable";
    public const string HistoryUnavailableCode = "backup.history_unavailable";

    public static string NextAction(string code) => code switch
    {
        BackupStore.RootUnwritableCode =>
            "Make the backup folder writable by the account the application runs as, then press Back up now.",
        BackupStore.FolderNotRecognizedCode =>
            "Mount the backup drive or put the folder back; the next attempt then follows by itself. If the folder is "
            + "new or was emptied on purpose, press Use this folder.",
        BackupService.InLibraryFolderCode =>
            "Give the backups a folder of their own in the server's configuration and restart, or remove the library folder. "
            + "Then press Back up now.",
        BackupService.WriteFailedCode =>
            "Check the free space and ownership of the backup folder, then press Back up now.",
        BackupService.StorageLowCode =>
            "Free some space on the backup volume or lower the free-space floor in the settings. The next attempt follows by itself.",
        "backup.tool_missing" =>
            "Install the PostgreSQL client tools of the server's major version where the application runs, then press Back up now.",
        "backup.tool_failed" or "backup.dump_failed" =>
            "Read the application log for the database tool's error, fix what it names, then press Back up now.",
        "backup.timed_out" =>
            "The dump took longer than its limit. Take the backup at a quieter hour, or give backups more time in the "
            + "installation's configuration (see the backup and restore guide).",
        BackupService.InProgressCode =>
            "Nothing to do: another backup was already running and it produces the set.",
        InterruptedCode =>
            "The application stopped while the backup was running. The next attempt follows by itself.",
        "backup.corrupt" =>
            "This set does not match its manifest. Do not restore it; take a new backup and keep a copy off this machine.",
        "backup.manifest_unreadable" =>
            "The set's manifest is missing or damaged. Do not restore it; take a new backup.",
        BackupService.SetUnreadableCode =>
            "Its files could not be read. Look at the owner of the files and at the drive of the backup folder, then check the set again.",
        SetMissingCode =>
            "Its files are not in the backup folder. Check that the drive is mounted. If the files are gone, press Back up now.",
        FolderUnreadableCode =>
            "Make the backup folder readable by the account the application runs as.",
        HistoryUnavailableCode =>
            "The record of backups and checks could not be read just now. If this stays, read the application log.",
        _ => "Read the application log around the time of the attempt, then press Back up now.",
    };

    /// <summary>The error code a journal reason starts with, or the code for a run that left none.</summary>
    public static string CodeOf(string outcome, string? reason)
    {
        if (reason is not null && ReasonCode().Match(reason) is { Success: true } match)
        {
            return match.Groups[1].Value;
        }

        return outcome == BackupRunOutcome.Interrupted ? InterruptedCode : UnknownCode;
    }

    [GeneratedRegex(@"^\[([a-z][a-z0-9_.]{0,60})\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex ReasonCode();
}

/// <summary>
/// What an administrator may see of backups and do with them over HTTP: the status, a check of a set,
/// and whether a run is going. Nothing here returns a path, a connection detail or the dump itself.
/// </summary>
public sealed class BackupAdministration(
    BackupJournal journal,
    BackupStore store,
    BackupService service,
    ILiveOptions<BackupOptions> options,
    IAdminAudit audit,
    TimeProvider clock)
{
    private const int RecentRuns = 10;

    public async Task<BackupStatusView> StatusAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var current = options.Current;

        var history = await journal.ReadHistoryAsync(RecentRuns, cancellationToken);
        var sets = store.TryList();
        var runs = history?.RecentRuns ?? [];
        var lastRun = runs.Count > 0 ? new BackupRunSummary(runs[0].StartedAt, runs[0].Outcome) : null;

        return new BackupStatusView(
            current.Enabled,
            await service.IsRunningAsync(cancellationToken),
            current.Interval.TotalSeconds,
            current.KeepCount,
            current.Enabled ? BackupSchedule.NextDueAt(lastRun, current.Interval, now) : null,
            BackupStanding.Newest(sets, history, now),
            BackupStanding.LastVerified(sets, history),
            BackupStates.Unknown,
            history?.LastSuccess is { } success ? ToSuccess(success, now) : null,
            history?.LastFailure is { } failure ? ToFailure(failure, history.LastSuccess) : null,
            [.. runs.Select(run => ToRun(run, sets))],
            [.. (sets ?? []).Select(set => new BackupSetView(
                set.Stamp,
                set.CreatedAt,
                set.DumpSizeBytes,
                ToVerification(set, history)))],
            sets is not null,
            history is not null);
    }

    /// <summary>
    /// Checks one set by name and keeps the result and who asked. The name must be one the store issued;
    /// anything else is "no such backup", never a path to look at.
    /// </summary>
    public async Task<Result<BackupVerifyView>> VerifyAsync(
        string name,
        Guid actorId,
        CancellationToken cancellationToken = default)
    {
        if (store.Find(name) is not { } set)
        {
            return Result<BackupVerifyView>.Failure(new Error("backup.not_found", "There is no backup with that name."));
        }

        var verified = await service.VerifyAsync(set, cancellationToken);
        var now = clock.GetUtcNow();
        var code = verified.IsFailure ? verified.Error.Code : null;

        await journal.RecordVerificationAsync(
            set.Stamp,
            verified.IsSuccess ? BackupVerificationOutcome.Verified : BackupVerificationOutcome.Failed,
            code,
            actorId,
            now,
            cancellationToken);

        await audit.RecordAsync(
            new AdminAuditEntry(
                actorId,
                "backup.verified",
                "backup",
                set.Stamp,
                set.Stamp,
                verified.IsSuccess ? AdminAuditOutcome.Succeeded : AdminAuditOutcome.Failed,
                code),
            cancellationToken);

        return Result<BackupVerifyView>.Success(new BackupVerifyView(
            set.Stamp,
            verified.IsSuccess ? "verified" : "failed",
            now,
            code,
            code is null ? null : BackupAdvice.NextAction(code)));
    }

    /// <summary>Records who confirmed that the backup folder is a new or emptied one.</summary>
    public Task RecordFolderAcceptedAsync(Guid actorId, CancellationToken cancellationToken = default) =>
        audit.RecordAsync(new AdminAuditEntry(actorId, "backup.folder_accepted", "backup"), cancellationToken);

    /// <summary>Records who took a manual backup and how it ended, once it has ended.</summary>
    public Task RecordManualRunAsync(Guid actorId, Result<BackupManifest> outcome, CancellationToken cancellationToken = default)
    {
        // The scheduled run took the lock between the request's check and the start: it makes the set the
        // operator asked for, so the request did not fail, it was folded into that run.
        if (outcome.IsFailure && outcome.Error.Code == BackupService.InProgressCode)
        {
            return audit.RecordAsync(
                new AdminAuditEntry(actorId, "backup.deferred", "backup", Detail: BackupService.InProgressCode),
                cancellationToken);
        }

        return audit.RecordAsync(
            new AdminAuditEntry(
                actorId,
                "backup.created",
                "backup",
                outcome.IsSuccess ? BackupStore.StampFor(outcome.Value.CreatedAt) : null,
                null,
                outcome.IsSuccess ? AdminAuditOutcome.Succeeded : AdminAuditOutcome.Failed,
                outcome.IsFailure ? outcome.Error.Code : null),
            cancellationToken);
    }

    private static BackupSuccessView ToSuccess(BackupRun run, DateTimeOffset now)
    {
        var at = run.CompletedAt ?? run.StartedAt;
        return new BackupSuccessView(run.Stamp, at, run.DumpSizeBytes, Math.Max(0, (now - at).TotalSeconds));
    }

    private static BackupRunView ToRun(BackupRun run, IReadOnlyList<BackupSet>? sets) => new(
        run.StartedAt,
        run.CompletedAt,
        run.TriggeredBy,
        run.Outcome,
        run.Stamp,
        run.DumpSizeBytes,
        run.Outcome is BackupRunOutcome.Failed or BackupRunOutcome.Interrupted or BackupRunOutcome.Skipped
            ? BackupAdvice.CodeOf(run.Outcome, run.Reason)
            : null,
        BackupStanding.IsPresent(run, sets));

    private static BackupFailureView ToFailure(BackupRun failure, BackupRun? lastSuccess)
    {
        var code = BackupAdvice.CodeOf(failure.Outcome, failure.Reason);
        return new BackupFailureView(
            failure.StartedAt,
            code,
            BackupAdvice.NextAction(code),
            lastSuccess is not null && lastSuccess.StartedAt > failure.StartedAt);
    }

    private static BackupVerificationView ToVerification(BackupSet set, BackupHistory? history)
    {
        if (history is null)
        {
            return new BackupVerificationView(BackupStates.Unknown, null, null, null);
        }

        return history.Verifications.GetValueOrDefault(set.Stamp) is not { } row
            ? new BackupVerificationView("never", null, null, null)
            : new BackupVerificationView(
                row.Outcome == BackupVerificationOutcome.Verified ? "verified" : "failed",
                row.VerifiedAt,
                row.VerifiedBy,
                row.Reason);
    }
}
