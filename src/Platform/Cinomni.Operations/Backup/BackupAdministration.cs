using System.Text.RegularExpressions;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;

namespace Cinomni.Operations.Backup;

/// <summary>The newest backup that succeeded.</summary>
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
public sealed record BackupRunView(
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Trigger,
    string Outcome,
    string? Stamp,
    long? SizeBytes,
    string? ReasonCode);

/// <summary>What the last check of a set found.</summary>
/// <param name="State"><c>never</c>, <c>verified</c> or <c>failed</c>.</param>
public sealed record BackupVerificationView(string State, DateTimeOffset? At, Guid? By, string? ReasonCode);

/// <summary>One backup set: its name, size and whether it has been proven good.</summary>
public sealed record BackupSetView(string Name, DateTimeOffset CreatedAt, long SizeBytes, BackupVerificationView Verification);

/// <summary>Everything the backup card shows.</summary>
public sealed record BackupStatusView(
    bool Enabled,
    bool Running,
    double IntervalSeconds,
    int KeepCount,
    DateTimeOffset? NextDueAt,
    BackupSuccessView? LastSuccess,
    BackupFailureView? LastFailure,
    IReadOnlyList<BackupRunView> RecentRuns,
    IReadOnlyList<BackupSetView> Sets);

/// <summary>The result of checking one set.</summary>
public sealed record BackupVerifyView(string Name, string State, DateTimeOffset At, string? ReasonCode, string? NextAction);

/// <summary>What to do about each reason a backup can fail. The codes are the contract.</summary>
public static partial class BackupAdvice
{
    public const string InterruptedCode = "backup.interrupted";
    public const string UnknownCode = "backup.failed";

    public static string NextAction(string code) => code switch
    {
        BackupStore.RootUnwritableCode =>
            "Make the backup folder writable by the account the application runs as, then press Back up now.",
        BackupService.WriteFailedCode =>
            "Check the free space and ownership of the backup folder, then press Back up now.",
        BackupService.StorageLowCode =>
            "Free some space on the backup volume or lower the free-space floor in the settings. The next attempt follows by itself.",
        "backup.tool_missing" =>
            "Install the PostgreSQL client tools of the server's major version where the application runs, then press Back up now.",
        "backup.tool_failed" or "backup.dump_failed" =>
            "Read the application log for the database tool's error, fix what it names, then press Back up now.",
        "backup.timed_out" =>
            "The dump took longer than its limit. Raise Backup:Timeout or take the backup at a quieter hour.",
        BackupService.InProgressCode =>
            "Nothing to do: another backup was already running and it produces the set.",
        InterruptedCode =>
            "The application stopped while the backup was running. The next attempt follows by itself.",
        "backup.corrupt" =>
            "This set does not match its manifest. Do not restore it; take a new backup and keep a copy off this machine.",
        "backup.manifest_unreadable" =>
            "The set's manifest is missing or damaged. Do not restore it; take a new backup.",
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

        var runs = await journal.ReadRecentRunsAsync(RecentRuns, cancellationToken);
        var lastSuccess = await journal.ReadLastRunAsync([BackupRunOutcome.Succeeded], cancellationToken);
        var lastFailure = await journal.ReadLastRunAsync([BackupRunOutcome.Failed, BackupRunOutcome.Interrupted], cancellationToken);
        var verifications = await journal.ReadVerificationsAsync(cancellationToken);
        var lastRun = runs.Count > 0 ? new BackupRunSummary(runs[0].StartedAt, runs[0].Outcome) : null;

        return new BackupStatusView(
            current.Enabled,
            await service.IsRunningAsync(cancellationToken),
            current.Interval.TotalSeconds,
            current.KeepCount,
            current.Enabled ? BackupSchedule.NextDueAt(lastRun, current.Interval, now) : null,
            lastSuccess is null
                ? null
                : new BackupSuccessView(
                    lastSuccess.Stamp,
                    lastSuccess.CompletedAt ?? lastSuccess.StartedAt,
                    lastSuccess.DumpSizeBytes,
                    Math.Max(0, (now - (lastSuccess.CompletedAt ?? lastSuccess.StartedAt)).TotalSeconds)),
            lastFailure is null ? null : ToFailure(lastFailure, lastSuccess),
            [.. runs.Select(run => new BackupRunView(
                run.StartedAt,
                run.CompletedAt,
                run.TriggeredBy,
                run.Outcome,
                run.Stamp,
                run.DumpSizeBytes,
                run.Outcome is BackupRunOutcome.Failed or BackupRunOutcome.Interrupted or BackupRunOutcome.Skipped
                    ? BackupAdvice.CodeOf(run.Outcome, run.Reason)
                    : null))],
            [.. store.List().Select(set => new BackupSetView(
                set.Stamp,
                set.CreatedAt,
                set.DumpSizeBytes,
                ToVerification(verifications.GetValueOrDefault(set.Stamp))))]);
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

    private static BackupFailureView ToFailure(BackupRun failure, BackupRun? lastSuccess)
    {
        var code = BackupAdvice.CodeOf(failure.Outcome, failure.Reason);
        return new BackupFailureView(
            failure.StartedAt,
            code,
            BackupAdvice.NextAction(code),
            lastSuccess is not null && lastSuccess.StartedAt > failure.StartedAt);
    }

    private static BackupVerificationView ToVerification(BackupVerification? row) => row is null
        ? new BackupVerificationView("never", null, null, null)
        : new BackupVerificationView(
            row.Outcome == BackupVerificationOutcome.Verified ? "verified" : "failed",
            row.VerifiedAt,
            row.VerifiedBy,
            row.Reason);
}
