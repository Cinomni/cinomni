using Cinomni.Operations.Settings;

namespace Cinomni.Downloads.Application;

/// <summary>
/// How long a transfer may go without getting anywhere before it is given up and its goal looks for
/// another release. Live: an administrator changes them from the console and the next snapshot of every
/// transfer is judged by the new values.
/// </summary>
public sealed class TransferLimits
{
    /// <summary>
    /// Thirty days. Longer than any swarm is worth waiting for, and short of a value that would switch
    /// the limit off by accident.
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(30);

    /// <summary>How long a transfer whose content is known may move nothing.</summary>
    public required TimeSpan StallTimeout { get; init; }

    /// <summary>
    /// How long a magnet may take to say what it contains. Until it does nothing at all can be
    /// downloaded, and a swarm that does not answer that in a couple of hours is almost always empty.
    /// </summary>
    public required TimeSpan MetadataTimeout { get; init; }

    public static IEnumerable<SettingError> Check(TransferLimits candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.StallTimeout <= TimeSpan.Zero || candidate.StallTimeout > Longest)
        {
            yield return OutOfRange(TransferSettingDefinitions.StallTimeout, candidate.StallTimeout);
        }

        if (candidate.MetadataTimeout <= TimeSpan.Zero || candidate.MetadataTimeout > Longest)
        {
            yield return OutOfRange(TransferSettingDefinitions.MetadataTimeout, candidate.MetadataTimeout);
        }
    }

    private static SettingError OutOfRange(SettingDefinition definition, TimeSpan value) => new(
        [definition.Key],
        "settings.invalid_value",
        $"{definition.Key} must be longer than zero and at most {Longest.TotalDays:0} days (configured: {value}).");
}

/// <summary>The settable keys backed by <see cref="TransferLimits"/>.</summary>
public static class TransferSettingDefinitions
{
    private static readonly SettingValidation Limit = new(
        Required: true, MinValue: 60, MaxValue: 30 * 24 * 60 * 60, MaxLength: 32);

    public static readonly SettingDefinition StallTimeout = new(
        "downloads.stallTimeout",
        SettingKind.Duration,
        IsSecret: false,
        "Downloads:Transfers:StallTimeout",
        "1.00:00:00",
        Limit);

    public static readonly SettingDefinition MetadataTimeout = new(
        "downloads.metadataTimeout",
        SettingKind.Duration,
        IsSecret: false,
        "Downloads:Transfers:MetadataTimeout",
        "02:00:00",
        Limit);

    public static readonly IReadOnlyList<SettingDefinition> All = [StallTimeout, MetadataTimeout];

    /// <summary>
    /// Reads the limits in force. A key nobody stored or configured falls back to
    /// <paramref name="registered"/>, the options this composition was registered with, so a host built in
    /// code is judged by the values it was given.
    /// </summary>
    public static TransferLimits Bind(SettingsView view, TransferOptions registered) => new()
    {
        StallTimeout = view.GetTimeSpan(StallTimeout with { DefaultAsString = null }) ?? registered.StallTimeout,
        MetadataTimeout = view.GetTimeSpan(MetadataTimeout with { DefaultAsString = null }) ?? registered.MetadataTimeout,
    };
}
