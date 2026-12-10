using System.Globalization;
using Cinomni.Operations.Settings;

namespace Cinomni.Playback.Application;

/// <summary>
/// The operator's switch and space budget for prepared copies (Console → Settings → Playback), read live:
/// a change applies to the next copy started, and a smaller budget makes room at the next pass.
/// </summary>
public sealed record PreparedCopyOptions
{
    public const int DefaultSpaceGigabytes = 100;

    public static PreparedCopyOptions Default { get; } = new();

    /// <summary>Whether a stream that falls behind asks for a copy at all. Off: it only fails and says why, as before.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>The most disk every copy together may take, in gigabytes.</summary>
    public int SpaceGigabytes { get; init; } = DefaultSpaceGigabytes;

    public long SpaceBytes => (long)SpaceGigabytes * 1024 * 1024 * 1024;
}

/// <summary>The settable keys behind <see cref="PreparedCopyOptions"/>.</summary>
public static class PreparedCopySettingDefinitions
{
    public static readonly SettingDefinition Enabled = new(
        "playback.preparedCopies", SettingKind.Boolean, IsSecret: false,
        "Playback:PreparedCopies:Enabled", "true", new SettingValidation(Required: true));

    public static readonly SettingDefinition SpaceGigabytes = new(
        "playback.preparedCopySpaceGb", SettingKind.Number, IsSecret: false,
        "Playback:PreparedCopies:SpaceGigabytes",
        PreparedCopyOptions.DefaultSpaceGigabytes.ToString(CultureInfo.InvariantCulture),
        new SettingValidation(Required: true, MinValue: 5, MaxValue: 100_000));

    public static IReadOnlyList<SettingDefinition> All { get; } = [Enabled, SpaceGigabytes];

    public static PreparedCopyOptions Bind(SettingsView view) => new()
    {
        Enabled = view.GetBool(Enabled) ?? PreparedCopyOptions.Default.Enabled,
        SpaceGigabytes = view.GetInt(SpaceGigabytes) is { } gigabytes
            ? Math.Clamp(gigabytes, 5, 100_000)
            : PreparedCopyOptions.Default.SpaceGigabytes,
    };
}
