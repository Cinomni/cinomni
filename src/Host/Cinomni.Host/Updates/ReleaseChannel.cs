using Cinomni.Operations.Settings;

namespace Cinomni.Host.Updates;

/// <summary>Which releases an administrator wants to hear about. <see cref="Off"/> asks nobody.</summary>
internal enum ReleaseChannel
{
    /// <summary>No request is ever made. What every installation starts with.</summary>
    Off,

    /// <summary>Releases without a prerelease part.</summary>
    Stable,

    /// <summary>Stable, and the prereleases labelled <c>beta</c> or <c>rc</c>.</summary>
    Beta,

    /// <summary>Every published release, whatever its label.</summary>
    Alpha,
}

internal static class ReleaseChannelExtensions
{
    /// <summary>Whether a channel offers a version. Each channel holds everything the one before it does.</summary>
    public static bool Includes(this ReleaseChannel channel, SemanticVersion version) => channel switch
    {
        ReleaseChannel.Stable => !version.IsPrerelease,
        ReleaseChannel.Beta => !version.IsPrerelease || version.PrereleaseLabel is "beta" or "rc",
        ReleaseChannel.Alpha => true,
        _ => false,
    };
}

/// <summary>The one choice an administrator makes about new releases.</summary>
internal sealed class ReleaseCheckOptions
{
    public ReleaseChannel Channel { get; init; } = ReleaseChannel.Off;

    public static ReleaseCheckOptions Bind(SettingsView view) => new()
    {
        Channel = Parse(view.GetString(ReleaseCheckSettingDefinitions.Channel)),
    };

    /// <summary>A value nobody defined, such as a typing mistake in an environment variable, asks nobody.</summary>
    private static ReleaseChannel Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "stable" => ReleaseChannel.Stable,
        "beta" => ReleaseChannel.Beta,
        "alpha" => ReleaseChannel.Alpha,
        _ => ReleaseChannel.Off,
    };
}

/// <summary>The settable key behind <see cref="ReleaseCheckOptions"/>. Live: it applies without a restart.</summary>
internal static class ReleaseCheckSettingDefinitions
{
    public static readonly SettingDefinition Channel = new(
        "updates.channel",
        SettingKind.Enum,
        IsSecret: false,
        "Updates:Channel",
        "off",
        new SettingValidation(Required: true, MaxLength: 16, AllowedValues: ["off", "stable", "beta", "alpha"]));
}
