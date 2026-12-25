using Cinomni.Operations.Persistence;

namespace Cinomni.Operations.Backup;

/// <summary>
/// What is known about the newest backup, in one word. Taking a backup, checking it and restoring it are
/// three different facts: a dump that was written is <see cref="Unchecked"/> until somebody checks it, and no
/// state here says that it was ever restored.
/// </summary>
public static class BackupStates
{
    /// <summary>No backup has been taken.</summary>
    public const string None = "none";

    /// <summary>It was taken and its files are there. Nobody has checked them.</summary>
    public const string Unchecked = "unchecked";

    /// <summary>Its last check found that the dump matches its manifest.</summary>
    public const string Verified = "verified";

    /// <summary>Its last check failed, whatever an earlier one had found.</summary>
    public const string CheckFailed = "check_failed";

    /// <summary>It was recorded and its files are not in the backup folder.</summary>
    public const string Missing = "missing";

    /// <summary>The folder or the record of runs and checks could not be read, so nothing is claimed.</summary>
    public const string Unknown = "unknown";

    public static IReadOnlyList<string> All { get; } = [None, Unchecked, Verified, CheckFailed, Missing, Unknown];
}

/// <summary>The newest backup and what is known about it.</summary>
/// <param name="State">One of <see cref="BackupStates"/>.</param>
/// <param name="Name">The set's name, or <c>null</c> when there is none.</param>
/// <param name="CheckedAt">When it was last checked, whatever that found.</param>
/// <param name="ReasonCode">Why the state is not a good one; <c>null</c> when nothing is wrong.</param>
/// <param name="NextAction">What the administrator should do about it, in a sentence.</param>
public sealed record BackupNewestView(
    string State,
    string? Name,
    DateTimeOffset? CreatedAt,
    long? SizeBytes,
    double? AgeSeconds,
    DateTimeOffset? CheckedAt,
    string? ReasonCode,
    string? NextAction);

/// <summary>The newest set that is still there and whose last check was good.</summary>
public sealed record BackupVerifiedView(string Name, DateTimeOffset CreatedAt, DateTimeOffset CheckedAt);

/// <summary>What the journal remembers: the newest attempts, how the last ones ended, and the last check of each set.</summary>
public sealed record BackupHistory(
    IReadOnlyList<BackupRun> RecentRuns,
    BackupRun? LastSuccess,
    BackupRun? LastFailure,
    IReadOnlyDictionary<string, BackupVerification> Verifications);

/// <summary>
/// Works out what may be said about the newest backup from the two things that know: the folder and the
/// journal. Each can be unreadable on its own, and then the answer is "unknown" rather than a guess.
/// </summary>
internal static class BackupStanding
{
    /// <param name="sets">The complete sets in the folder, newest first; <c>null</c> when it could not be read.</param>
    /// <param name="history">What the journal remembers; <c>null</c> when it could not be read.</param>
    public static BackupNewestView Newest(IReadOnlyList<BackupSet>? sets, BackupHistory? history, DateTimeOffset now)
    {
        var present = sets is { Count: > 0 } ? sets[0] : null;
        var recorded = history?.LastSuccess is { Stamp: not null } run ? run : null;

        // The folder can hold a set the journal does not know (its bookkeeping is best effort, and a restored
        // database remembers only what it held), so the newest of the two is the newest backup.
        if (recorded is not null && string.CompareOrdinal(recorded.Stamp, present?.Stamp) > 0)
        {
            var state = sets is null ? BackupStates.Unknown : BackupStates.Missing;
            var code = sets is null ? BackupAdvice.FolderUnreadableCode : BackupAdvice.SetMissingCode;
            var at = recorded.CompletedAt ?? recorded.StartedAt;
            return View(state, recorded.Stamp, at, recorded.DumpSizeBytes, now, null, code);
        }

        if (present is null)
        {
            return sets is null ? Unknown(BackupAdvice.FolderUnreadableCode)
                : history is null ? Unknown(BackupAdvice.HistoryUnavailableCode)
                : new BackupNewestView(BackupStates.None, null, null, null, null, null, null, null);
        }

        if (history is null)
        {
            return View(
                BackupStates.Unknown, present.Stamp, present.CreatedAt, present.DumpSizeBytes, now, null, BackupAdvice.HistoryUnavailableCode);
        }

        return history.Verifications.GetValueOrDefault(present.Stamp) switch
        {
            null => View(BackupStates.Unchecked, present.Stamp, present.CreatedAt, present.DumpSizeBytes, now, null, null),
            { Outcome: BackupVerificationOutcome.Verified } good =>
                View(BackupStates.Verified, present.Stamp, present.CreatedAt, present.DumpSizeBytes, now, good.VerifiedAt, null),
            var bad => View(
                BackupStates.CheckFailed,
                present.Stamp,
                present.CreatedAt,
                present.DumpSizeBytes,
                now,
                bad.VerifiedAt,
                bad.Reason ?? BackupAdvice.UnknownCode),
        };
    }

    /// <summary>The newest set in the folder whose last check was good, or <c>null</c> when none is known to be.</summary>
    public static BackupVerifiedView? LastVerified(IReadOnlyList<BackupSet>? sets, BackupHistory? history) =>
        (sets ?? [])
            .Select(set => (Set: set, Check: history?.Verifications.GetValueOrDefault(set.Stamp)))
            .Where(entry => entry.Check?.Outcome == BackupVerificationOutcome.Verified)
            .Select(entry => new BackupVerifiedView(entry.Set.Stamp, entry.Set.CreatedAt, entry.Check!.VerifiedAt))
            .FirstOrDefault();

    /// <summary>Whether the set a run made is still in the folder; <c>null</c> when it made none or the folder cannot be read.</summary>
    public static bool? IsPresent(BackupRun run, IReadOnlyList<BackupSet>? sets) =>
        run.Stamp is null || sets is null ? null : sets.Any(set => string.Equals(set.Stamp, run.Stamp, StringComparison.Ordinal));

    private static BackupNewestView Unknown(string code) =>
        new(BackupStates.Unknown, null, null, null, null, null, code, BackupAdvice.NextAction(code));

    private static BackupNewestView View(
        string state,
        string? name,
        DateTimeOffset createdAt,
        long? sizeBytes,
        DateTimeOffset now,
        DateTimeOffset? checkedAt,
        string? code) =>
        new(
            state,
            name,
            createdAt,
            sizeBytes,
            Math.Max(0, (now - createdAt).TotalSeconds),
            checkedAt,
            code,
            code is null ? null : BackupAdvice.NextAction(code));
}
