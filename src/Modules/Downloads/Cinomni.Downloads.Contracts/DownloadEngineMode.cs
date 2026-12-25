namespace Cinomni.Downloads.Contracts;

/// <summary>Which download engine this installation was set up to use.</summary>
public enum DownloadEngineMode
{
    /// <summary>The torrent sidecar. What an installation that says nothing gets.</summary>
    Sidecar = 0,

    /// <summary>An external qBittorrent.</summary>
    Qbittorrent = 1,

    /// <summary>
    /// None, on purpose: an installation that plays media it already has and acquires nothing. Nothing
    /// polls an engine, nothing waits on one, and everything that would need one says it is not set up.
    /// </summary>
    None = 2,
}

/// <summary>Reads the configured engine. The one place the spelling of <c>Downloads:Engine</c> is decided.</summary>
public static class DownloadEngineModes
{
    /// <summary>The configuration key, so the module and the host cannot disagree about it.</summary>
    public const string ConfigurationKey = "Downloads:Engine";

    /// <summary>The reason acquisition answers with when there is no engine.</summary>
    public const string NotConfiguredCode = "downloads.not_configured";

    /// <summary>Anything but a recognised name is the default, so a typo keeps today's behaviour.</summary>
    public static DownloadEngineMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "none" => DownloadEngineMode.None,
        "qbittorrent" => DownloadEngineMode.Qbittorrent,
        _ => DownloadEngineMode.Sidecar,
    };
}
