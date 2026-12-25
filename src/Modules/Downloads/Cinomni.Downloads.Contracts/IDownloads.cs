namespace Cinomni.Downloads.Contracts;

/// <summary>
/// Read model of download tasks and their file/history trail. The write side is driven by
/// integration events (<c>DownloadQueued</c>) and the sidecar status stream, not by a public
/// command interface — Downloads owns the download, no other module controls it and
/// no caller reaches into the engine).
/// </summary>
public interface IDownloadQuery
{
    Task<IReadOnlyList<DownloadTaskSummary>> ListActiveAsync(CancellationToken cancellationToken = default);

    Task<DownloadTaskDetail?> GetAsync(DownloadTaskId id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The installation's torrent egress state: whether a tunnel is configured, whether traffic was
    /// last verified inside it, and what the policy did about it. Answers from what was persisted at
    /// the last observation, so it costs one row and is safe to poll.
    /// </summary>
    Task<TunnelEgressStatus> GetTunnelStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// What became of each of these acquisition attempts: whether a download is working on it, or how it
    /// ended. An attempt this module knows nothing about is simply absent, which is how Acquisition learns
    /// that nobody is working on a goal that believes otherwise.
    /// </summary>
    Task<IReadOnlyList<AttemptDownload>> FindByAttemptsAsync(
        IReadOnlyCollection<Guid> attemptIds, CancellationToken cancellationToken = default);

    /// <summary>The releases handed over that are not downloads yet, oldest first, and what each waits for.</summary>
    Task<IReadOnlyList<WaitingDownloadSummary>> ListWaitingAsync(CancellationToken cancellationToken = default);
}
