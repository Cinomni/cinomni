namespace Cinomni.Kernel.Failures;

/// <summary>
/// Whose fault a failure is. It travels with every failure of a download, an import or a search, because
/// the answer decides what happens next: only a bad release is worth replacing by another one.
/// </summary>
public enum FailureClass
{
    /// <summary>
    /// The release or its files are bad: a dead swarm, a refused NZB, a file that is not a video. The
    /// release is not offered to that goal again, and the attempt counts.
    /// </summary>
    Release = 1,

    /// <summary>
    /// Something of this installation is not working: a full disk, a missing mount, the engine, the
    /// network, the analyser. The release is not to blame, so it waits and is tried again.
    /// </summary>
    Environment = 2,

    /// <summary>An indexer or a metadata provider did not answer. Waited out like <see cref="Environment"/>.</summary>
    Provider = 3,

    /// <summary>A person stopped it. Nothing failed, so nothing is excluded and no attempt is spent.</summary>
    Manual = 4,
}

/// <summary>
/// The wire form of a <see cref="FailureClass"/>: its name. Events and queued commands are stored as
/// JSON and outlive the version that wrote them, so a payload that carries no class, or one this version
/// has never heard of, reads as <see cref="FailureClass.Release"/> — what every failure was before the
/// class existed.
/// </summary>
public static class FailureClasses
{
    public static string ToWire(this FailureClass failureClass) => failureClass.ToString();

    public static FailureClass Parse(string? wire) =>
        Enum.TryParse<FailureClass>(wire, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : FailureClass.Release;
}

/// <summary>One failure as the module that saw it describes it.</summary>
/// <param name="Reason">A plain sentence for a person. Never a URL, a credential or a raw exception.</param>
/// <param name="Code">A stable machine-readable name for the same thing, when there is one.</param>
public sealed record Failure(string Reason, FailureClass Class = FailureClass.Release, string? Code = null);
