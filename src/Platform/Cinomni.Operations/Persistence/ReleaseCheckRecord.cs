namespace Cinomni.Operations.Persistence;

/// <summary>
/// What the optional check for new releases last did and last learned: one row for the installation, so a
/// restart keeps the answer, the failure and the waits, and the console works without a connection.
/// Absent until the first check, which an installation that never turns the check on never makes.
/// </summary>
public sealed class ReleaseCheckRecord
{
    /// <summary>The only id there is.</summary>
    public const int SingleId = 1;

    public int Id { get; init; } = SingleId;

    public DateTimeOffset? LastAttemptAt { get; set; }

    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>Why the last attempt did not succeed, as a code; null once one has.</summary>
    public string? FailureReason { get; set; }

    /// <summary>The HTTP status behind <see cref="FailureReason"/>, when there was one.</summary>
    public int? FailureStatus { get; set; }

    public int ConsecutiveFailures { get; set; }

    /// <summary>When the scheduled check may run next.</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>Nobody asks again before this, not even by hand: the minimum gap, or what a rate limit asked for.</summary>
    public DateTimeOffset? NotBefore { get; set; }

    /// <summary>Sent back so an unchanged list is not downloaded twice. It describes <see cref="Releases"/>.</summary>
    public string? ETag { get; set; }

    /// <summary>The last known releases as JSON, already validated: a version and a date each.</summary>
    public string? Releases { get; set; }
}
