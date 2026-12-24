namespace Cinomni.Operations.Persistence;

/// <summary>
/// A decision an administrator took about a setup step. Only decisions are stored: whether a step is
/// done is always read from the installation's real state, never from here, so a stored flag can never
/// say "done" for something that is not.
/// </summary>
public sealed class SetupDecision
{
    /// <summary>The step's id, or the id of the playback-only choice.</summary>
    public required string Step { get; init; }

    public DateTimeOffset DecidedAt { get; set; }

    /// <summary>The account that decided, as an opaque id.</summary>
    public Guid DecidedBy { get; set; }
}
