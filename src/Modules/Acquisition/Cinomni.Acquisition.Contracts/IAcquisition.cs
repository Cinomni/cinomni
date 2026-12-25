using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Results;

namespace Cinomni.Acquisition.Contracts;

/// <summary>
/// Write surface of the Acquisition module. Both operations are idempotent: creating an intent is
/// keyed by target (one persistent goal per monitored target), selecting a candidate is keyed by
/// the originating evaluation.
/// </summary>
public interface IAcquisitionCommands
{
    /// <summary>
    /// An administrator asked to try this goal again now. An exhausted goal is reopened with a fresh
    /// attempt budget; a searching one stops waiting. Either way its search is due at once and starts by
    /// itself within a minute (<c>AcquisitionSearchDue</c>); a caller that also asks Monitoring for a
    /// search of <see cref="AcquisitionIntentSummary.TargetId"/> only makes it sooner.
    /// </summary>
    /// <returns>
    /// The goal as it now stands; <see cref="AcquisitionErrors.IntentNotFound"/> or
    /// <see cref="AcquisitionErrors.NotRetryable"/> otherwise.
    /// </returns>
    Task<Result<AcquisitionIntentSummary>> RetryAsync(Guid intentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// An administrator called off the attempt in progress (candidate selected, downloading or importing).
    /// The goal goes back to searching, its transfer is removed unless another goal still needs it, and the
    /// release is not held against: it is excluded only when <paramref name="excludeRelease"/> says it was
    /// bad, which also spends the attempt. Until the wait runs out the goal takes only what a person chooses.
    /// </summary>
    /// <returns>
    /// The goal as it now stands; <see cref="AcquisitionErrors.IntentNotFound"/> or
    /// <see cref="AcquisitionErrors.NoAttemptInProgress"/> otherwise.
    /// </returns>
    Task<Result<AcquisitionIntentSummary>> CancelAttemptAsync(
        Guid intentId, bool excludeRelease = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels every goal of a work removed from the catalog. Idempotent: a goal already cancelled is left
    /// as it is, so a redelivery changes nothing. Each goal it cancels is announced with
    /// <c>AcquisitionCancelled</c>, which is what makes Downloads drop the goal's torrents.
    /// </summary>
    /// <param name="deleteFiles">Carried onward: whether the downloaded files should be deleted too.</param>
    Task CancelWorkGoalsAsync(Guid workId, bool deleteFiles, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the persistent goal for a monitored target and drives it to <c>Searching</c>
    /// (Requested→Planned→Searching), emitting <c>AcquisitionRequested</c>. No-op if the target
    /// already has an intent; returns the existing id.
    /// </summary>
    /// <param name="unitId">
    /// The catalog unit the goal is for (the work id for a movie, the season/episode id for a series
    /// leaf). Optional and trailing so existing callers are unaffected; supplying it is what lets an
    /// import close the sibling goals one season pack satisfied.
    /// </param>
    Task<AcquisitionIntentId> CreateIntentAsync(
        Guid targetId,
        Guid workId,
        string mode,
        Guid? unitId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a candidate selected by Decision into the target's goal and hands its download off
    /// (Searching→CandidateSelected→Downloading), emitting <c>CandidateSelected</c> and
    /// <c>DownloadQueued</c>. No-op if the goal is not searchable or the evaluation was already
    /// selected.
    /// </summary>
    /// <param name="unitIds">
    /// The catalog units the selected release covers. Optional and trailing so existing callers are
    /// unaffected; when omitted the goal's own work id is used, which is the movie unit.
    /// </param>
    /// <param name="release">What the release is, kept on the attempt so it can be shown; optional.</param>
    /// <param name="chosenByHand">
    /// Whether a person picked it. A goal waiting out a problem of the installation takes only that.
    /// </param>
    Task SelectCandidateAsync(
        Guid evaluationId,
        Guid targetId,
        string releaseGuid,
        string downloadUrl,
        IReadOnlyList<Guid>? unitIds = null,
        AttemptRelease? release = null,
        string? protocol = null,
        bool chosenByHand = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms the in-flight attempt began transferring (⇠ Downloads' <c>DownloadStarted</c>).
    /// No-op unless the goal is still Downloading (idempotent, tolerant of out-of-order delivery).
    /// </summary>
    /// <param name="attemptId">
    /// The attempt this is about. Feedback about any but the goal's latest one changes nothing: a late
    /// report on an earlier download must not move a later one. Null, on a command queued by an earlier
    /// version, is taken as the latest. The same holds for every report below.
    /// </param>
    Task MarkDownloadStartedAsync(Guid intentId, Guid? attemptId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Advances the goal to Importing on a completed download (⇠ Downloads' <c>DownloadCompleted</c>).
    /// No-op unless the goal is still Downloading.
    /// </summary>
    Task MarkDownloadCompletedAsync(Guid intentId, Guid? attemptId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the goal to searching (or exhausts it) on a failed download (⇠ Downloads'
    /// <c>DownloadFailed</c>), emitting <c>AcquisitionRetrying</c>/<c>AcquisitionFailed</c>. No-op
    /// unless the goal is still Downloading.
    /// </summary>
    /// <param name="failureClass">
    /// Whose fault it was. Only <see cref="FailureClass.Release"/> spends the attempt and excludes the
    /// release; anything else is waited out and tried again.
    /// </param>
    Task MarkDownloadFailedAsync(
        Guid intentId,
        string reason,
        FailureClass failureClass = FailureClass.Release,
        string? code = null,
        Guid? attemptId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The same outcome for a release that never became a download at all (⇠ Downloads'
    /// <c>DownloadNotStarted</c>). Applies only while <paramref name="attemptId"/> is still the goal's
    /// current attempt, so a late report about an earlier attempt cannot fail a later one.
    /// </summary>
    Task MarkDownloadNotStartedAsync(
        Guid intentId,
        Guid attemptId,
        string reason,
        FailureClass failureClass = FailureClass.Release,
        string? code = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Meets the goal on a successful import (⇠ Import's <c>ImportCompleted</c>): Importing → Available,
    /// emitting <c>AcquisitionSucceeded</c>. No-op unless the goal is still Importing (idempotent,
    /// tolerant of out-of-order delivery). When the attempt is named the content is known to be this
    /// goal's, so a report that overtook the end of the download, or arrived after the goal had given the
    /// attempt up, still meets it. That attempt, and no other, is recorded as imported, whatever state it
    /// and the goal were in.
    /// </summary>
    /// <param name="assetId">What was registered, kept with the attempt; optional.</param>
    Task MarkImportedAsync(
        Guid intentId, Guid? attemptId = null, Guid? assetId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the goal to searching (or exhausts it) on a failed import (⇠ Import's
    /// <c>ImportFailed</c>), emitting <c>AcquisitionRetrying</c>/<c>AcquisitionFailed</c>. No-op
    /// unless the goal is still Importing.
    /// </summary>
    Task MarkImportFailedAsync(
        Guid intentId,
        string reason,
        FailureClass failureClass = FailureClass.Release,
        string? code = null,
        Guid? attemptId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Meets every goal whose unit is in <paramref name="unitIds"/> (⇠ Import's <c>ImportCompleted</c>),
    /// emitting one <c>AcquisitionSucceeded</c> per goal met. This is how one season-pack attempt
    /// closes the N episode goals it satisfied — goals that never opened an attempt of their own and
    /// otherwise had no legal way to reach <c>Available</c>. A goal still downloading or importing its own
    /// release is met too, its attempt stopped and given back, and the transfer is let go of once nothing else
    /// needs it.
    /// Re-running is a no-op (the import feedback is at-least-once).
    /// </summary>
    Task MarkUnitsSatisfiedAsync(
        IReadOnlyList<Guid> unitIds,
        Guid assetId,
        CancellationToken cancellationToken = default);
}

/// <summary>Read model of acquisition goals and their attempt/history trail.</summary>
public interface IAcquisitionQuery
{
    Task<IReadOnlyList<AcquisitionIntentSummary>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of the goals in any of <paramref name="states"/> (every goal when none is named), the newest first,
    /// with how many there are in all. There is a goal for everything the library ever acquired, so a page that
    /// only shows some of them must not read the rest.
    /// </summary>
    Task<AcquisitionIntentPage> PageAsync(
        IReadOnlyCollection<IntentState> states,
        int offset,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>The goals with these ids, the newest first. Unknown ids are absent.</summary>
    Task<IReadOnlyList<AcquisitionIntentSummary>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);

    Task<AcquisitionIntentSummary?> GetByTargetAsync(Guid targetId, CancellationToken cancellationToken = default);

    Task<AcquisitionIntentDetail?> GetAsync(Guid intentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The releases that were imported for any of these units, whichever goal they were for: one line per unit
    /// and import, the latest import first. A release that is offered again as something better is still the
    /// same file.
    /// </summary>
    Task<IReadOnlyList<ImportedRelease>> ListImportedReleasesAsync(
        IReadOnlyCollection<Guid> unitIds,
        CancellationToken cancellationToken = default);
}

/// <summary>A release that was imported for a unit.</summary>
/// <param name="ReleaseTitle">Its name; null on one chosen before that was recorded.</param>
/// <param name="AssetId">
/// The library asset the import registered, the first when there were several. Null on an import from before that
/// was recorded, some of which say imported and never landed: another release had met their goal.
/// </param>
public sealed record ImportedRelease(Guid UnitId, string ReleaseGuid, string? ReleaseTitle, Guid? AssetId);

/// <summary>
/// What a release chosen by hand needs from the goal it is for before it is handed over: a goal that is busy
/// with another attempt lets it go, an exhausted one is reopened. Asked by Decision, which answers the
/// person at once instead of letting the choice vanish in a goal that cannot take it.
/// </summary>
public interface IGoalChoice
{
    /// <param name="targetId">The monitored target the release was found for.</param>
    /// <param name="unitIds">The units the release covers, when it covers more than the target's own.</param>
    /// <returns>
    /// Success when the goal is ready to take the release; otherwise
    /// <see cref="AcquisitionErrors.CannotTakeRelease"/> with the reason in the message, or
    /// <see cref="AcquisitionErrors.NoGoal"/> when there is none.
    /// </returns>
    Task<Result> ClearTheWayAsync(
        Guid targetId, IReadOnlyList<Guid>? unitIds = null, CancellationToken cancellationToken = default);
}
