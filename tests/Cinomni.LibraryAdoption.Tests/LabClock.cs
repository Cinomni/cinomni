namespace Cinomni.LibraryAdoption.Tests;

/// <summary>The real clock, which a test can push forward to make a wait be over.</summary>
internal sealed class LabClock : TimeProvider
{
    private TimeSpan _ahead;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;

    public void Advance(TimeSpan time) => _ahead += time;
}
