using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Failures;

namespace Cinomni.Acquisition.Persistence;

/// <summary>
/// One immutable attempt within an intent (append-only): the release that was tried and
/// how it ended. A failure closes the attempt in its terminal state while the parent intent opens a fresh
/// attempt (case #6). One thing still changes a closed attempt: its files landing after all, because what is
/// in the library outweighs what was given up on (<see cref="RecordLanding"/>).
/// </summary>
public sealed class AcquisitionAttempt
{
    public Guid Id { get; init; }

    public Guid IntentId { get; init; }

    /// <summary>1-based position of this attempt within its intent.</summary>
    public int Ordinal { get; init; }

    /// <summary>The Decision evaluation that selected this candidate (correlation + idempotency).</summary>
    public Guid EvaluationId { get; init; }

    public required string ReleaseGuid { get; init; }

    public required string DownloadUrl { get; init; }

    public const int ReleaseTitleMaxLength = 500;

    public const int IndexerNameMaxLength = 200;

    /// <summary>
    /// What the release was when it was chosen: title, indexer and swarm as the indexer reported them.
    /// Kept so the attempt can say what it tried; null on an attempt opened before this was recorded.
    /// </summary>
    public string? ReleaseTitle { get; init; }

    public string? IndexerName { get; init; }

    public int? Seeders { get; init; }

    public int? Leechers { get; init; }

    public AttemptState State { get; internal set; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>When the attempt reached a terminal state (imported or failed).</summary>
    public DateTimeOffset? ClosedAt { get; internal set; }

    public string? FailureReason { get; internal set; }

    /// <summary>Whose fault it was. Null while it has not failed, and on one that failed before this was recorded.</summary>
    public FailureClass? FailureClass { get; internal set; }

    public string? FailureCode { get; internal set; }

    public const int FailureCodeMaxLength = 100;

    /// <summary>
    /// The library asset its import registered, or the first of several. Null while nothing of it landed, and on
    /// one that landed before this was recorded: what its file turned out to be is then not known.
    /// </summary>
    public Guid? LandedAssetId { get; private set; }

    /// <summary>The catalog units this attempt claims (one for a movie or episode, N for a pack).</summary>
    public List<AcquisitionAttemptUnit> Units { get; } = [];

    internal void ClaimUnits(IEnumerable<Guid> unitIds)
    {
        foreach (var unitId in unitIds.Distinct())
        {
            Units.Add(new AcquisitionAttemptUnit { AttemptId = Id, UnitId = unitId });
        }
    }

    internal void MarkDownloading() => State = AttemptState.Downloading;

    /// <summary>True until the attempt ends: only an open one can still be reported on.</summary>
    internal bool IsOpen => State is AttemptState.Started or AttemptState.Downloading;

    /// <summary>
    /// An import that names this attempt has put its files in the library, whatever was made of the attempt
    /// before. Idempotent: an import can report twice, and the first asset stands.
    /// </summary>
    /// <returns>False when that was already on record.</returns>
    internal bool RecordLanding(Guid? assetId, DateTimeOffset now)
    {
        if (State == AttemptState.Imported && (LandedAssetId is not null || assetId is null))
        {
            return false;
        }

        if (State != AttemptState.Imported)
        {
            Close(AttemptState.Imported, null, now);
        }

        LandedAssetId = assetId;
        return true;
    }

    internal void Close(AttemptState terminal, Failure? failure, DateTimeOffset now)
    {
        State = terminal;
        FailureReason = Text.Truncate(failure?.Reason, 500);
        FailureClass = failure?.Class;
        FailureCode = Text.Truncate(failure?.Code, FailureCodeMaxLength);
        ClosedAt = now;
    }
}
