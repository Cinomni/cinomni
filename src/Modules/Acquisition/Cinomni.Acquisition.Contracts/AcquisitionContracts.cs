using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Acquisition.Contracts;

/// <summary>The failures the Acquisition module answers a caller with. Stable codes the HTTP surface maps.</summary>
public static class AcquisitionErrors
{
    public const string IntentNotFound = "acquisition.intent_not_found";

    public const string NotRetryable = "acquisition.not_retryable";

    /// <summary>The goal has no attempt in progress to call off.</summary>
    public const string NoAttemptInProgress = "acquisition.no_attempt_in_progress";

    /// <summary>The goal cannot take a release chosen by hand right now; the message says why.</summary>
    public const string CannotTakeRelease = "acquisition.cannot_take_release";

    /// <summary>
    /// Nothing is after this content, or not yet: the goal of a title just added is made in the background.
    /// Whoever asked knows which of the two it is.
    /// </summary>
    public const string NoGoal = "acquisition.no_goal";
}

/// <summary>
/// The stable names of the failures Acquisition itself concludes, beside the ones it is told by
/// Downloads and Import. They cross HTTP as they are, so one that has shipped is never renamed.
/// </summary>
public static class AcquisitionFailureCodes
{
    /// <summary>The goal waited for a download that does not exist any more.</summary>
    public const string DownloadVanished = "acquisition.download_vanished";

    /// <summary>The download finished and no import ever took it.</summary>
    public const string ImportVanished = "acquisition.import_vanished";

    /// <summary>A person called off the attempt in progress, or chose another release over it.</summary>
    public const string CancelledByPerson = "acquisition.cancelled_by_person";

    /// <summary>The goal's content arrived another way while its own attempt was still downloading.</summary>
    public const string SatisfiedElsewhere = "acquisition.satisfied_elsewhere";
}

/// <summary>Stable internal identity of an acquisition intent (UUIDv7).</summary>
public readonly record struct AcquisitionIntentId(Guid Value)
{
    public static AcquisitionIntentId New() => new(Uuid7.New());

    public override string ToString() => Value.ToString();
}

/// <summary>Stable internal identity of a single acquisition attempt (UUIDv7).</summary>
public readonly record struct AcquisitionAttemptId(Guid Value)
{
    public static AcquisitionAttemptId New() => new(Uuid7.New());

    public override string ToString() => Value.ToString();
}

/// <summary>
/// The lifecycle of the persistent acquisition goal (case #6). A download or import
/// failure returns the goal to <see cref="Searching"/> — the intent is never lost, only retried,
/// until it either lands (<see cref="Available"/>) or exhausts its attempts (<see cref="Exhausted"/>).
/// </summary>
public enum IntentState
{
    Requested = 1,
    Planned = 2,
    Searching = 3,
    CandidateSelected = 4,
    Downloading = 5,
    Importing = 6,
    Available = 7,
    Exhausted = 8,

    /// <summary>The work was removed from the catalog; the goal ends here and is never retried.</summary>
    Cancelled = 9,
}

/// <summary>The lifecycle of one immutable attempt within an intent (append-only).</summary>
public enum AttemptState
{
    Started = 1,
    Downloading = 2,
    Imported = 3,
    FailedDownload = 4,
    FailedImport = 5,
}

/// <summary>What a goal does next by itself, so that "nothing is happening" always has an explanation.</summary>
public enum GoalAction
{
    /// <summary>Nothing: it has its content, it gave up, or its title was removed.</summary>
    None = 0,

    /// <summary>It looks for a release: at the time given, or with the next regular search when there is none.</summary>
    Search = 1,

    /// <summary>A download is working on it.</summary>
    WaitForDownload = 2,

    /// <summary>An import is working on it.</summary>
    WaitForImport = 3,
}

/// <summary>The last thing that went wrong with a goal. It stays readable after the goal moves on.</summary>
/// <param name="At">When it failed; null on a goal that failed before this was recorded.</param>
public sealed record GoalFailure(string Reason, FailureClass Class, string? Code, DateTimeOffset? At);

/// <summary>Projection of an acquisition goal's current state.</summary>
/// <param name="AttemptCount">
/// Attempts that count against <paramref name="MaxAttempts"/>: the ones a release spent. An attempt that
/// ended for a reason outside the release is on record and does not count.
/// </param>
/// <param name="UnitId">
/// The catalog unit the goal is for. Trailing optional; null on a goal created before unit
/// correlation existed, and on a movie goal whose unit is simply its work id.
/// </param>
/// <param name="LastFailure">The last failure, or null when nothing has failed.</param>
/// <param name="NextActionAt">When <paramref name="NextAction"/> happens, when it has a time of its own.</param>
/// <param name="OutsideFailures">
/// How many times in a row it failed for reasons outside the release; it gives up only after many of them.
/// </param>
public sealed record AcquisitionIntentSummary(
    AcquisitionIntentId Id,
    Guid TargetId,
    Guid WorkId,
    IntentState State,
    int AttemptCount,
    int MaxAttempts,
    string? SelectedReleaseGuid,
    Guid? UnitId = null,
    GoalFailure? LastFailure = null,
    GoalAction NextAction = GoalAction.None,
    DateTimeOffset? NextActionAt = null,
    int OutsideFailures = 0);

/// <summary>One page of goals; <see cref="Total"/> counts every goal in the states asked for, not just this page.</summary>
public sealed record AcquisitionIntentPage(IReadOnlyList<AcquisitionIntentSummary> Items, int Total, int Offset, int Limit);

/// <summary>Bounds for the paged list of goals.</summary>
public static class IntentPaging
{
    /// <summary>Page size applied when a caller does not ask for one.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Hard ceiling: a caller asking for more gets this.</summary>
    public const int MaxPageSize = 200;

    /// <summary>The most goals one read by id answers.</summary>
    public const int MaxIds = 100;

    /// <summary>Clamps a requested page size into <c>[1, <see cref="MaxPageSize"/>]</c>; below 1 reads as the default.</summary>
    public static int Clamp(int limit) => limit switch
    {
        < 1 => DefaultPageSize,
        > MaxPageSize => MaxPageSize,
        _ => limit,
    };
}

/// <summary>What a tried release was, as the indexer described it when it was chosen.</summary>
/// <param name="Seeders">Seeders the indexer reported, or null when it did not say.</param>
/// <param name="Leechers">Leechers the indexer reported, or null when it did not say.</param>
public sealed record AttemptRelease(string Title, string IndexerName, int? Seeders, int? Leechers);

/// <summary>Projection of one attempt: which release was tried and how it ended.</summary>
/// <param name="Release">What the release was; null for an attempt opened before this was recorded.</param>
/// <param name="FailureClass">Whose fault the failure was; null while the attempt has not failed.</param>
public sealed record AcquisitionAttemptSummary(
    AcquisitionAttemptId Id,
    int Ordinal,
    string ReleaseGuid,
    AttemptState State,
    DateTimeOffset StartedAt,
    DateTimeOffset? ClosedAt,
    string? FailureReason,
    AttemptRelease? Release = null,
    FailureClass? FailureClass = null,
    string? FailureCode = null);

/// <summary>One immutable line of the intent's transition history (append-only, observability).</summary>
public sealed record AcquisitionHistoryEntry(
    int Seq,
    IntentState From,
    IntentState To,
    string Trigger,
    DateTimeOffset OccurredAt,
    string? Note);

/// <summary>The full, explainable view of a goal: its state, every attempt, and its history.</summary>
public sealed record AcquisitionIntentDetail(
    AcquisitionIntentSummary Intent,
    IReadOnlyList<AcquisitionAttemptSummary> Attempts,
    IReadOnlyList<AcquisitionHistoryEntry> History);
