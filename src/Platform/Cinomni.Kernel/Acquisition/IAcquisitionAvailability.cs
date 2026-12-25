namespace Cinomni.Kernel.Acquisition;

/// <summary>
/// Whether this installation can acquire anything at all. An installation that plays media it already
/// has deliberately runs without a download engine, and everything that would start an acquisition asks
/// here first, so it can answer with the reason instead of starting work that can only fail.
/// <para>
/// The default is available. Only an installation that says otherwise in its configuration is not.
/// </para>
/// </summary>
public interface IAcquisitionAvailability
{
    /// <summary>Whether acquisition can run.</summary>
    bool IsAvailable { get; }

    /// <summary>The code that says why not; <c>null</c> when it is available.</summary>
    string? Reason { get; }
}

/// <summary>The default: acquisition is available, as it has always been.</summary>
public sealed class AcquisitionAvailable : IAcquisitionAvailability
{
    public bool IsAvailable => true;

    public string? Reason => null;
}

/// <summary>Acquisition is off on purpose, for the stated reason.</summary>
/// <param name="reason">The code to answer with.</param>
public sealed class AcquisitionUnavailable(string reason) : IAcquisitionAvailability
{
    public bool IsAvailable => false;

    public string? Reason { get; } = reason;
}
