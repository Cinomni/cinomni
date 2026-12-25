using Cinomni.Downloads.Contracts;
using Cinomni.Kernel.Failures;

namespace Cinomni.Downloads.Engine;

/// <summary>
/// Reads whose fault an engine's error is. Both engines report a torrent in error as text, and what
/// tells a full disk from a torrent whose pieces do not add up is only that text.
/// </summary>
public static class EngineErrors
{
    /// <summary>
    /// The operating system's own words for a disk, a mount or a permission in the way, plus the two
    /// names <see cref="QbittorrentState"/> gives: that client only enters its error states over its files.
    /// </summary>
    private static readonly string[] AboutStorage =
    [
        "no space left",
        "not enough space",
        "disk full",
        "quota exceeded",
        "read-only file system",
        "permission denied",
        "input/output error",
        "no such file or directory",
        "no such device",
        "stale file handle",
        "transport endpoint is not connected",
        "too many open files",
        "outside the sidecar's data root",
        "qbittorrent-error",
        "qbittorrent-missing-files",
    ];

    public static bool IsAboutStorage(string? error) =>
        error is not null && AboutStorage.Any(words => error.Contains(words, StringComparison.OrdinalIgnoreCase));

    public static Failure Classify(string error) => IsAboutStorage(error)
        ? new Failure(error, FailureClass.Environment, DownloadFailureCodes.StorageError)
        : new Failure(error, FailureClass.Release, DownloadFailureCodes.EngineError);
}
