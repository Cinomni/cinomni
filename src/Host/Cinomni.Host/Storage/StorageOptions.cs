using System.Globalization;
using Cinomni.Operations.Settings;

namespace Cinomni.Host.Storage;

/// <summary>
/// The free-space floor, editable while the installation runs. One floor for the installation: the same
/// number feeds the readiness probe and the storage guard, so "degraded" on the console and "writes are
/// paused" can never disagree about where the line is.
/// </summary>
internal sealed record StorageOptions
{
    /// <summary>Five gibibytes — what the readiness probe has always used.</summary>
    public const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;

    public long MinFreeBytes { get; init; } = DefaultMinFreeBytes;
}

/// <summary>The settable keys behind <see cref="StorageOptions"/>.</summary>
internal static class StorageSettingDefinitions
{
    public const string MinFreeBytesKey = "storage.minFreeBytes";

    /// <summary>
    /// It reads the path the readiness floor has always been configured at, so an installation that set
    /// <c>Observability:Readiness:MinFreeDiskBytes</c> keeps its value and a stored change overrides it.
    /// The ceiling is a petabyte: far above any disk this runs on, far below an overflow.
    /// </summary>
    public static readonly SettingDefinition MinFreeBytes = new(
        MinFreeBytesKey,
        SettingKind.Number,
        IsSecret: false,
        "Observability:Readiness:MinFreeDiskBytes",
        StorageOptions.DefaultMinFreeBytes.ToString(CultureInfo.InvariantCulture),
        new SettingValidation(Required: true, MinValue: 0, MaxValue: 1_000_000_000_000_000, MaxLength: 16, Pattern: "^[0-9]+$"));

    public static IReadOnlyList<SettingDefinition> All { get; } = [MinFreeBytes];

    public static StorageOptions Bind(SettingsView view) => new()
    {
        MinFreeBytes = Math.Max(0, view.GetLong(MinFreeBytes) ?? StorageOptions.DefaultMinFreeBytes),
    };
}
