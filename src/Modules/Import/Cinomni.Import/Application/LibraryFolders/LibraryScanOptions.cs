using Cinomni.Operations.Settings;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// How often the library folders are compared with the disk without anybody asking. Zero switches the
/// periodic scan off; one asked for by hand always runs.
/// </summary>
public sealed class LibraryScanOptions
{
    internal const string IntervalKey = "library.scanInterval";

    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(30);

    /// <summary>
    /// How often the scheduler asks whether a folder is due. It is what a shorter interval is rounded up
    /// to, and the longest a change of the setting takes to be noticed.
    /// </summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    public TimeSpan Interval { get; init; } = TimeSpan.FromDays(1);

    public static IEnumerable<SettingError> Check(LibraryScanOptions candidate)
    {
        if (candidate.Interval < TimeSpan.Zero || candidate.Interval > MaxInterval)
        {
            yield return new SettingError(
                [IntervalKey],
                "settings.invalid_value",
                $"The library scan interval must be between zero and {MaxInterval} (configured: {candidate.Interval}).");
        }
    }
}

/// <summary>The one settable key backed by <see cref="LibraryScanOptions"/>.</summary>
public static class LibraryScanSettingDefinitions
{
    public static readonly SettingDefinition Interval = new(
        LibraryScanOptions.IntervalKey,
        SettingKind.Duration,
        IsSecret: false,
        "Import:LibraryFolders:ScanInterval",
        "1.00:00:00",
        // Zero is the off position, which the shared duration preset would not allow.
        new SettingValidation(Required: true, MinValue: 0, MaxValue: 30 * 24 * 60 * 60, MaxLength: 32));
}
