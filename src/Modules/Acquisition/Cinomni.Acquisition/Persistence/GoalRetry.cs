namespace Cinomni.Acquisition.Persistence;

/// <summary>
/// How long a goal waits after a failure before it looks again, and how much of the same trouble it
/// puts up with. Pure numbers, kept apart from the state machine that applies them.
/// </summary>
public static class GoalRetry
{
    /// <summary>
    /// After a bad release: another one is wanted at once. The minute lets Decision record the
    /// exclusion first, or the search would find the same release again.
    /// </summary>
    public static readonly TimeSpan AfterBadRelease = TimeSpan.FromMinutes(1);

    /// <summary>
    /// After a person stopped a download: long enough to choose another release or to give the title up,
    /// short enough that a goal somebody forgot about still moves on by itself.
    /// </summary>
    public static readonly TimeSpan AfterManualStop = TimeSpan.FromHours(6);

    public static readonly TimeSpan FirstOutsideWait = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan LongestOutsideWait = TimeSpan.FromHours(6);

    /// <summary>
    /// How many times in a row the same goal may fail for reasons outside the release before it gives
    /// up. Generous on purpose — it covers more than four days — because giving up costs a person a
    /// visit and waiting costs nothing.
    /// </summary>
    public const int MaxOutsideFailures = 24;

    /// <summary>
    /// How many consecutive looks may find nobody working on a goal before it is moved on. The looks
    /// happen once a minute and only while the application runs, so an installation that was switched
    /// off for a night does not come back condemning goals whose feedback is still in the queue.
    /// </summary>
    public const int UnattendedLimit = 15;

    /// <summary>The wait before the next search after <paramref name="consecutive"/> outside failures: it doubles up to six hours.</summary>
    public static TimeSpan OutsideWait(int consecutive)
    {
        // Eight doublings already pass the cap; the clamp only keeps the shift from overflowing.
        var doublings = Math.Clamp(consecutive - 1, 0, 8);
        var wait = TimeSpan.FromTicks(FirstOutsideWait.Ticks << doublings);
        return wait < LongestOutsideWait ? wait : LongestOutsideWait;
    }
}
