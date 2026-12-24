namespace Cinomni.Downloads.Tests;

/// <summary>A clock a test moves by hand, so hours of waiting cost nothing.</summary>
internal sealed class MutableClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => Now;
}
