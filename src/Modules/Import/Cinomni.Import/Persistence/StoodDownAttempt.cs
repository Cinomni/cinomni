namespace Cinomni.Import.Persistence;

/// <summary>
/// An acquisition attempt nobody waits for any more: it failed, or its goal was met another way or
/// cancelled. Kept because that news can arrive before the download finishes, when there is no import job
/// to tell yet, and the import that then starts must not land files for a goal that moved on.
/// </summary>
public sealed class StoodDownAttempt
{
    /// <summary>
    /// How long it is remembered. A download that finishes later than this was forgotten by everybody, and
    /// an import job of its own no longer needs the row: it stopped when it was told.
    /// </summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(90);

    public Guid AttemptId { get; init; }

    public Guid IntentId { get; init; }

    public DateTimeOffset At { get; init; }
}
