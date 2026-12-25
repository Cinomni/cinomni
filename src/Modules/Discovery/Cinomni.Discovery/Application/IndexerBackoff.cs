namespace Cinomni.Discovery.Application;

/// <summary>
/// How long an indexer that failed a search is left alone, and when that becomes worth telling someone.
/// Pure numbers: the first wait is short, because most outages are a blip, and each failure in a row
/// doubles it up to a ceiling, so an indexer that is down for a day is asked a few times and not hundreds.
/// </summary>
public static class IndexerBackoff
{
    public static readonly TimeSpan First = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan Longest = TimeSpan.FromHours(6);

    /// <summary>Failures in a row before the indexer is reported as degraded.</summary>
    public const int DegradedAfter = 3;

    /// <summary>The wait after <paramref name="consecutiveFailures"/> failures in a row.</summary>
    public static TimeSpan After(int consecutiveFailures)
    {
        // Seven doublings already pass the ceiling; the clamp only keeps the shift from overflowing.
        var doublings = Math.Clamp(consecutiveFailures - 1, 0, 7);
        var wait = TimeSpan.FromTicks(First.Ticks << doublings);
        return wait < Longest ? wait : Longest;
    }
}
