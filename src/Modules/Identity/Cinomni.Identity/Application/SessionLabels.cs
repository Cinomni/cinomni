namespace Cinomni.Identity.Application;

/// <summary>
/// Reduces a user agent to the two words a person recognises their own device by, such as "Firefox on
/// Linux". That label is all that is kept: the raw string is a fingerprint and says far more than the
/// account's owner needs to tell one sign-in from another.
/// </summary>
public static class SessionLabels
{
    public const int MaximumLength = 60;

    public static string From(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return "Unknown device";
        }

        // Order matters: Edge and Opera both say Chrome, Chrome says Safari, and Android says Linux.
        var browser = Contains(userAgent, "Edg/", "EdgA/", "EdgiOS/") ? "Edge"
            : Contains(userAgent, "OPR/", "Opera") ? "Opera"
            : Contains(userAgent, "Firefox/", "FxiOS/") ? "Firefox"
            : Contains(userAgent, "Chrome/", "CriOS/", "Chromium/") ? "Chrome"
            : Contains(userAgent, "Safari/") ? "Safari"
            : null;

        var system = Contains(userAgent, "Android") ? "Android"
            : Contains(userAgent, "iPhone", "iPad", "iPod") ? "iOS"
            : Contains(userAgent, "Windows") ? "Windows"
            : Contains(userAgent, "Mac OS X", "Macintosh") ? "macOS"
            : Contains(userAgent, "CrOS") ? "ChromeOS"
            : Contains(userAgent, "Linux", "X11") ? "Linux"
            : null;

        return (browser, system) switch
        {
            (not null, not null) => $"{browser} on {system}",
            (not null, null) => browser,
            (null, not null) => $"App on {system}",
            _ => "Unknown device",
        };
    }

    private static bool Contains(string value, params string[] needles) =>
        needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));
}
