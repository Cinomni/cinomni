using System.Globalization;
using Cinomni.Playback.Persistence;

namespace Cinomni.Playback.Application;

/// <summary>Where a copy that is not ready yet stands, for the viewer who asked to play its file.</summary>
/// <param name="Remaining">How long until it should be ready, including the copies ahead of it in the queue.</param>
/// <param name="Ahead">How many copies are made before this one.</param>
public sealed record PreparedCopyProgress(PreparedCopyState State, TimeSpan Remaining, int Ahead);

/// <summary>
/// Pure arithmetic over what the rows record: how long a copy still needs, and how to say that to a
/// viewer. Never a promise — the speed is the last one measured, and a stream somebody starts in the
/// meantime takes the CPU first — so the words round generously.
/// </summary>
public static class PreparedCopyEstimate
{
    /// <summary>The speed assumed before anything was measured: half real time, a 4K source on a few cores.</summary>
    public const double AssumedSpeed = 0.5;

    /// <summary>What joining the pieces and encoding the sound adds, at the least.</summary>
    private static readonly TimeSpan JoinAllowance = TimeSpan.FromMinutes(2);

    /// <summary>How long one copy still needs on its own: the video left at its speed, then the join.</summary>
    public static TimeSpan Remaining(PreparedCopy copy)
    {
        var speed = copy.Speed is > 0 and var measured ? measured : AssumedSpeed;
        var left = Math.Max(0, copy.DurationSeconds - copy.PreparedSeconds);

        // Joining reads the whole source once for its sound: about a hundredth of the runtime, never less
        // than the allowance.
        var join = TimeSpan.FromSeconds(Math.Max(JoinAllowance.TotalSeconds, copy.DurationSeconds / 100));
        return TimeSpan.FromSeconds(Math.Min(left / speed, TimeSpan.FromDays(30).TotalSeconds)) + join;
    }

    /// <summary>
    /// The progress of <paramref name="copy"/> with <paramref name="queue"/> — every copy queued or being
    /// made, this one included — in the order the worker takes them: the one being made first, then the
    /// oldest request.
    /// </summary>
    public static PreparedCopyProgress Progress(PreparedCopy copy, IReadOnlyList<PreparedCopy> queue)
    {
        var ahead = queue
            .Where(other => other.Id != copy.Id && other.IsInProgress && IsAhead(other, copy))
            .ToList();
        var remaining = ahead.Aggregate(Remaining(copy), (total, other) => total + Remaining(other));
        return new PreparedCopyProgress(copy.State, remaining, ahead.Count);
    }

    /// <summary>"about 1 hour 20 minutes", "a few minutes": a duration in words a viewer can plan around.</summary>
    public static string Describe(TimeSpan remaining)
    {
        if (remaining < TimeSpan.FromMinutes(5))
        {
            return "a few minutes";
        }

        if (remaining < TimeSpan.FromHours(1))
        {
            var minutes = (int)Math.Ceiling(remaining.TotalMinutes / 5) * 5;
            return minutes >= 60 ? "about 1 hour" : $"about {minutes} minutes";
        }

        if (remaining < TimeSpan.FromHours(24))
        {
            var tens = (int)Math.Ceiling(remaining.TotalMinutes / 10);
            var hours = tens / 6;
            var minutes = tens % 6 * 10;
            var hourWords = hours == 1 ? "1 hour" : string.Create(CultureInfo.InvariantCulture, $"{hours} hours");
            return minutes == 0 ? $"about {hourWords}" : $"about {hourWords} {minutes} minutes";
        }

        var days = (int)Math.Ceiling(remaining.TotalDays);
        return days == 1 ? "about a day" : string.Create(CultureInfo.InvariantCulture, $"about {days} days");
    }

    /// <summary>The sentence a viewer reads when the file they asked for is still being prepared.</summary>
    public static string Sentence(PreparedCopyProgress progress) =>
        progress.Ahead switch
        {
            0 when progress.State == PreparedCopyState.Preparing =>
                $"It is being prepared now and should be ready in {Describe(progress.Remaining)}.",
            0 => $"It is next in line and should be ready in {Describe(progress.Remaining)}.",
            1 => $"One other title is being prepared first; this one should be ready in {Describe(progress.Remaining)}.",
            var count => $"{count} other titles are being prepared first; this one should be ready in {Describe(progress.Remaining)}.",
        };

    private static bool IsAhead(PreparedCopy other, PreparedCopy copy) =>
        (other.State, copy.State) switch
        {
            (PreparedCopyState.Preparing, PreparedCopyState.Queued) => true,
            (PreparedCopyState.Queued, PreparedCopyState.Preparing) => false,
            _ => other.RequestedAt < copy.RequestedAt || (other.RequestedAt == copy.RequestedAt && other.Id.CompareTo(copy.Id) < 0),
        };
}
