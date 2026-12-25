using Cinomni.Downloads.Contracts;
using Cinomni.Kernel.Storage;

namespace Cinomni.Downloads.Persistence;

/// <summary>
/// Raised when an operation is refused because the staging disk takes no more writes: resuming a held
/// download, or handing a new release to the engine. The counterpart of <see cref="NetworkHoldException"/>
/// and a type of its own for the same reason: the API answers it with a conflict that says why, and a
/// queued add waits it out instead of spending its attempts on a disk that is full.
/// </summary>
public sealed class StorageHoldException : InvalidOperationException
{
    private StorageHoldException(string message, Guid downloadTaskId, string reason)
        : base(message)
    {
        DownloadTaskId = downloadTaskId;
        Reason = reason;
    }

    /// <summary>An existing task refusing to leave its hold.</summary>
    public StorageHoldException(Guid downloadTaskId, string reason)
        : this(
            $"Download {downloadTaskId} is held because the staging storage takes no more writes ({reason}).",
            downloadTaskId,
            reason)
    {
    }

    /// <summary>The task that refused, or <see cref="Guid.Empty"/> when no task exists yet.</summary>
    public Guid DownloadTaskId { get; }

    /// <summary>What the storage guard answered, one of <see cref="StorageReasons"/>.</summary>
    public string Reason { get; }

    /// <summary>A release that was never handed to the engine, because there is nowhere to write it.</summary>
    public static StorageHoldException ForNewDownload(string reason) => new(
        $"The staging storage takes no more writes ({reason}), so no new download is handed to the engine. "
        + "It starts when there is room again.",
        Guid.Empty,
        reason);

    /// <summary>
    /// The published code of a storage hold: a mount that is gone, or a folder that may not be written to, is
    /// not a disk that is full.
    /// </summary>
    public static string CodeOf(string? reason) => reason is StorageReasons.Missing or StorageReasons.InLibraryFolder
        ? DownloadFailureCodes.StorageUnavailable
        : DownloadFailureCodes.StorageLow;
}
