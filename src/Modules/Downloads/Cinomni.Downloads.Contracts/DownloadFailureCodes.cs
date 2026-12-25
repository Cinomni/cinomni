namespace Cinomni.Downloads.Contracts;

/// <summary>
/// The stable names of the ways a download fails or waits. They cross the event bus and HTTP as they
/// are, so one that has shipped is never renamed.
/// </summary>
public static class DownloadFailureCodes
{
    /// <summary>The transfer moved nothing for longer than the stall timeout.</summary>
    public const string Stalled = "downloads.stalled";

    /// <summary>A magnet never said what it contains.</summary>
    public const string MetadataTimeout = "downloads.metadata_timeout";

    /// <summary>The torrent's name leaves it no folder of its own.</summary>
    public const string UnusableName = "downloads.unusable_name";

    /// <summary>The engine gave up on the torrent itself.</summary>
    public const string EngineError = "downloads.engine_error";

    /// <summary>The engine could not write or read the files.</summary>
    public const string StorageError = "downloads.storage_error";

    /// <summary>The engine no longer had the transfer and could not take it back.</summary>
    public const string Lost = "downloads.lost";

    /// <summary>An administrator removed the download before it finished.</summary>
    public const string Removed = "downloads.removed";

    /// <summary>The release could not be handed to the engine, for no more precise reason.</summary>
    public const string NotStarted = "downloads.not_started";

    /// <summary>The indexer's link no longer leads to the release, or to anything the engine accepts.</summary>
    public const string LinkUnusable = "downloads.link_unusable";

    /// <summary>The indexer did not serve the release file just now.</summary>
    public const string IndexerUnavailable = "downloads.indexer_unavailable";

    /// <summary>The download engine did not answer.</summary>
    public const string EngineUnavailable = "downloads.engine_unavailable";

    /// <summary>Downloads are held because torrent traffic is not verifiably inside the tunnel.</summary>
    public const string NetworkHeld = "downloads.network_held";

    /// <summary>Downloads wait because the staging disk is below its reserve.</summary>
    public const string StorageLow = "downloads.storage_low";

    /// <summary>Downloads wait because the staging folder is not there, which is what a missing mount looks like.</summary>
    public const string StorageUnavailable = "downloads.storage_unavailable";

    /// <summary>The download client already has this torrent, and nothing proves that this installation added it.</summary>
    public const string HeldElsewhere = "downloads.held_elsewhere";

    /// <summary>No Usenet server is configured.</summary>
    public const string UsenetNotConfigured = "downloads.usenet_not_configured";

    /// <summary>The Usenet server did not answer for longer than its grace.</summary>
    public const string UsenetUnavailable = "downloads.usenet_unavailable";

    /// <summary>The Usenet server no longer holds part of the release.</summary>
    public const string UsenetIncomplete = "downloads.usenet_incomplete";

    /// <summary>The NZB could not be read.</summary>
    public const string NzbUnreadable = "downloads.nzb_unreadable";

    /// <summary>The NZB is not a plain video file, which is all that is supported.</summary>
    public const string NzbRefused = "downloads.nzb_refused";
}
