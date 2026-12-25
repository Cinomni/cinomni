namespace Cinomni.E2E.Host;

/// <summary>
/// The clock the modules read, which a journey can move forward. Every wait the product has — an indexer
/// left alone for five minutes, a goal that looks again in six hours, a transfer that is "not moving" after
/// ten minutes — is arithmetic on this clock, so moving it is the same as the time having passed. It only
/// goes forward and it stands for nothing but the wait: the process's own timers still run in real time,
/// which is why a journey that moves it still has to wait for the scheduler's next tick.
/// </summary>
internal sealed class ShiftableClock : TimeProvider
{
    private long _offsetTicks;

    /// <summary>How far ahead of the real clock this one is.</summary>
    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;

    public void Advance(TimeSpan by)
    {
        if (by < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(by), "The clock only moves forward.");
        }

        Interlocked.Add(ref _offsetTicks, by.Ticks);
    }
}
