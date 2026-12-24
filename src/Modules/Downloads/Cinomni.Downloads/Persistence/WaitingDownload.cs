using Cinomni.Kernel.Failures;

namespace Cinomni.Downloads.Persistence;

/// <summary>
/// A release Acquisition handed over that has not become a download yet: the engine did not answer, the
/// indexer did not serve the file, the tunnel or the disk is holding everything. One row per attempt,
/// deleted when the download is created or reported as never started.
/// <para>
/// It exists so that waiting is visible. The command that keeps trying carries no reason anybody
/// can read, and without a row a goal in this state looked exactly like one whose download had vanished.
/// </para>
/// </summary>
public sealed class WaitingDownload
{
    private const int CodeMaxLength = 100;
    private const int ReasonMaxLength = 500;

    /// <summary>
    /// How long a row nobody touches is still believed. The command that owns it retries every few minutes
    /// at most, so an older one belongs to a command that is gone, and must not keep its goal waiting.
    /// </summary>
    public static readonly TimeSpan BelievedFor = TimeSpan.FromHours(1);

    public Guid AttemptId { get; init; }

    public Guid IntentId { get; init; }

    public Guid WorkId { get; init; }

    /// <summary>The published code of what it waits for.</summary>
    public string Code { get; private set; } = string.Empty;

    /// <summary>Whose fault it is, as the name of a <see cref="Kernel.Failures.FailureClass"/>.</summary>
    public string FailureClass { get; private set; } = string.Empty;

    /// <summary>A fixed sentence, never the underlying error: that can quote the indexer's link.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>How many times it has been tried.</summary>
    public int Tries { get; private set; }

    public DateTimeOffset Since { get; init; }

    public DateTimeOffset LastTriedAt { get; private set; }

    /// <summary>When it is tried again, or null when the command queue's own backoff decides.</summary>
    public DateTimeOffset? NextTryAt { get; private set; }

    /// <summary>When the goal was given up, or null. The add still queued for it then does nothing.</summary>
    public DateTimeOffset? AbandonedAt { get; private set; }

    public Failure Why => new(Reason, FailureClasses.Parse(FailureClass), Code);

    public static WaitingDownload Start(Guid attemptId, Guid intentId, Guid workId, DateTimeOffset now) => new()
    {
        AttemptId = attemptId,
        IntentId = intentId,
        WorkId = workId,
        Since = now,
        LastTriedAt = now,
    };

    /// <summary>
    /// An attempt called off before its release got here. The row only says so to the add that is still
    /// queued; it is trimmed with the other rows nobody touches.
    /// </summary>
    public static WaitingDownload CalledOff(Guid attemptId, Guid intentId, DateTimeOffset now) => new()
    {
        AttemptId = attemptId,
        IntentId = intentId,
        Since = now,
        LastTriedAt = now,
        AbandonedAt = now,
    };

    /// <summary>Records one more try that did not become a download.</summary>
    public void TriedAgain(Failure why, DateTimeOffset? nextTryAt, DateTimeOffset now)
    {
        Code = Text.Truncate(why.Code, CodeMaxLength) ?? string.Empty;
        FailureClass = why.Class.ToWire();
        Reason = Text.Truncate(why.Reason, ReasonMaxLength) ?? string.Empty;
        Tries += 1;
        LastTriedAt = now;
        NextTryAt = nextTryAt;
    }
}
