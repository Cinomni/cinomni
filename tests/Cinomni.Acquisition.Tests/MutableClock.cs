namespace Cinomni.Acquisition.Tests;

/// <summary>A clock a test moves by hand.</summary>
internal sealed class MutableClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}
