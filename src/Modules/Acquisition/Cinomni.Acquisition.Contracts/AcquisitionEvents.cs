using Cinomni.Kernel.Messaging;

namespace Cinomni.Acquisition.Contracts;

/// <summary>Stable registered names of the Acquisition integration events.</summary>
public static class AcquisitionEventNames
{
    public const string AcquisitionRequested = "acquisition.requested";
    public const string CandidateSelected = "acquisition.candidate-selected";
    public const string DownloadQueued = "acquisition.download-queued";
    public const string AcquisitionSucceeded = "acquisition.succeeded";
    public const string AcquisitionFailed = "acquisition.failed";
    public const string AcquisitionRetrying = "acquisition.retrying";
    public const string AcquisitionAttemptFailed = "acquisition.attempt-failed";
    public const string AcquisitionCancelled = "acquisition.cancelled";
    public const string AcquisitionSearchDue = "acquisition.search-due";
}

/// <summary>
/// A persistent acquisition goal was created for a monitored target (the intent is born in
/// <c>Searching</c>). Consumed by Notifications. Ids travel as raw <see cref="Guid"/> for wire
/// stability.
/// </summary>
public sealed record AcquisitionRequested(Guid IntentId, Guid WorkId, Guid TargetId) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-requested:{IntentId}";
}

/// <summary>
/// A candidate release (chosen by Decision) was accepted into the goal and an attempt opened.
/// Distinct from <see cref="DownloadQueued"/>: this records the choice, that records the hand-off.
/// </summary>
public sealed record CandidateSelected(
    Guid IntentId,
    Guid TargetId,
    Guid EvaluationId,
    string ReleaseGuid) : DomainEvent
{
    public override string IdempotencyKey => $"candidate-selected:{IntentId}:{EvaluationId}";
}

/// <summary>
/// A release was handed off to the download subsystem. Carries the reference the downloader
/// needs; <see cref="SavePath"/> is left null so Downloads resolves placement from its own config.
/// <see cref="WorkId"/>/<see cref="TargetId"/> ride along as opaque correlation the downstream
/// modules echo forward (Downloads → Import → Library/Catalog), so the eventual asset can be tied to
/// its work and monitored target without any module reaching across a boundary.
/// </summary>
/// <param name="UnitIds">
/// The catalog units this download is meant to satisfy — the work id for a movie, the episode ids
/// for a season pack. Trailing optional: this payload is persisted as jsonb, so an in-flight 1.x
/// row deserializes with it null.
/// </param>
public sealed record DownloadQueued(
    Guid AttemptId,
    Guid IntentId,
    Guid WorkId,
    Guid TargetId,
    string ReleaseGuid,
    string DownloadUrl,
    string? SavePath,
    IReadOnlyList<Guid>? UnitIds = null,
    string? Protocol = null) : DomainEvent
{
    public override string IdempotencyKey => $"download-queued:{AttemptId}";
}

/// <summary>
/// A goal ended because its work was removed from the catalog. Consumed by Downloads, which drops every
/// torrent the goal claimed — and, when <paramref name="DeleteFiles"/> is true, the files it downloaded —
/// and by Import, which drops an import of that goal that was still waiting.
/// </summary>
/// <param name="AttemptId">The goal's last attempt; null when it never made one, and on an older payload.</param>
public sealed record AcquisitionCancelled(
    Guid IntentId, Guid WorkId, bool DeleteFiles, Guid? AttemptId = null) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-cancelled:{IntentId}";
}

/// <summary>
/// The goal was met: content was imported and is now available. Consumed by Requests/Notifications, and
/// by Import, which drops an import of that goal that was still waiting when it was met.
/// </summary>
/// <param name="AttemptId">The goal's last attempt; null when it never made one, and on an older payload.</param>
public sealed record AcquisitionSucceeded(Guid IntentId, Guid WorkId, Guid? AttemptId = null) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-succeeded:{IntentId}";
}

/// <summary>
/// The goal gave up without landing content: it spent its attempts, or the same outside problem kept
/// it from starting for days. The intent reaches a terminal <c>Exhausted</c> state; an administrator's
/// retry reopens it.
/// </summary>
/// <param name="FailureClass">
/// Whose fault the last failure was, as the name of a <c>FailureClass</c>; null on an older payload,
/// which means the release.
/// </param>
/// <param name="Code">The machine-readable name of the last failure, when it had one.</param>
/// <param name="AttemptId">The attempt that ended it. Null on an older payload.</param>
public sealed record AcquisitionFailed(
    Guid IntentId,
    Guid WorkId,
    string Reason,
    int AttemptCount,
    string? FailureClass = null,
    string? Code = null,
    Guid? AttemptId = null) : DomainEvent
{
    // Keyed by the attempt so each distinct exhaustion is delivered once. The attempt count did that
    // while every failure spent one; now a goal can give up twice at the same count.
    public override string IdempotencyKey =>
        AttemptId is { } attempt ? $"acquisition-failed:{IntentId}:{attempt}" : $"acquisition-failed:{IntentId}:{AttemptCount}";
}

/// <summary>
/// One attempt at a goal ended without content — the download died or its import did — on a named
/// release, whether or not the goal has attempts left. Consumed by Decision, which stops offering that
/// release to that goal when the release was to blame: its ranking is deterministic, so without being
/// told it would pick the same release on the next sweep. Consumed by Import too, which stops an import
/// of that attempt that had not landed anything yet.
/// </summary>
/// <param name="Reason">What the attempt recorded, bounded; shown to an operator explaining the skip.</param>
/// <param name="FailureClass">
/// Whose fault it was, as the name of a <c>FailureClass</c>. Only the release's own fault excludes it;
/// null on an older payload means exactly that.
/// </param>
/// <param name="Code">The machine-readable name of the failure, when it had one.</param>
public sealed record AcquisitionAttemptFailed(
    Guid IntentId,
    Guid TargetId,
    Guid AttemptId,
    string ReleaseGuid,
    string Reason,
    string? FailureClass = null,
    string? Code = null) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-attempt-failed:{AttemptId}";
}

/// <summary>
/// An attempt failed but attempts remain — the goal survives and returns to searching
/// (case #6). Carries the next attempt ordinal for correlation.
/// </summary>
/// <param name="FailureClass">As on <see cref="AcquisitionAttemptFailed"/>.</param>
/// <param name="NextActionAt">When the goal is due to search again by itself. Null on an older payload.</param>
public sealed record AcquisitionRetrying(
    Guid IntentId,
    Guid TargetId,
    string Reason,
    int NextAttempt,
    string? FailureClass = null,
    DateTimeOffset? NextActionAt = null) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-retrying:{IntentId}:{NextAttempt}";
}

/// <summary>
/// The wait a failed goal was given is over, and it wants its target searched again. Consumed by
/// Monitoring, which owns the search cadence and lifts the target's cooldown. Published once per wait,
/// so a goal whose search finds nothing falls back to the ordinary sweep instead of asking for ever.
/// </summary>
/// <param name="DueAt">When the search was due, which is what tells two waits of one goal apart.</param>
public sealed record AcquisitionSearchDue(Guid IntentId, Guid TargetId, DateTimeOffset DueAt) : DomainEvent
{
    public override string IdempotencyKey => $"acquisition-search-due:{IntentId}:{DueAt.UtcTicks}";
}
