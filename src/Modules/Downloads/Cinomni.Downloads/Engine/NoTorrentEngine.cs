using Cinomni.Downloads.Contracts;

namespace Cinomni.Downloads.Engine;

/// <summary>
/// The engine of an installation that has none on purpose (<c>Downloads:Engine=None</c>). Nothing is
/// ever reached: reads answer with what a missing torrent would, and anything that would change a
/// transfer says the engine is not configured, with the code the interface shows.
/// <para>
/// It exists so the rest of the module keeps its one shape — a service that takes an engine — without a
/// sidecar to dial, a health probe to run or a log line to write for a process that was never meant to be there.
/// </para>
/// </summary>
public sealed class NoTorrentEngine : ITorrentEngine
{
    public Task<TorrentAdded> AddAsync(TorrentAddRequest request, CancellationToken cancellationToken = default) =>
        throw new DownloadEngineNotConfiguredException();

    public async IAsyncEnumerable<TorrentSnapshot> StreamStatusAsync(
        string infoHash,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    public Task<TorrentSnapshot?> GetStatusAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult<TorrentSnapshot?>(null);

    public Task PauseAsync(string infoHash, CancellationToken cancellationToken = default) =>
        throw new DownloadEngineNotConfiguredException();

    public Task ResumeAsync(string infoHash, CancellationToken cancellationToken = default) =>
        throw new DownloadEngineNotConfiguredException();

    public Task SetFilePrioritiesAsync(
        string infoHash,
        IReadOnlyDictionary<int, FilePriorityLevel> priorities,
        CancellationToken cancellationToken = default) =>
        throw new DownloadEngineNotConfiguredException();

    public Task<IReadOnlyList<TorrentFileInfo>> ListFilesAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TorrentFileInfo>>([]);

    public Task<byte[]?> SaveResumeDataAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult<byte[]?>(null);

    public Task RemoveAsync(string infoHash, bool deleteFiles, CancellationToken cancellationToken = default) =>
        throw new DownloadEngineNotConfiguredException();

    public Task<TunnelObservation> ObserveTunnelAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(TunnelObservation.Unreachable(string.Empty, DateTimeOffset.UtcNow));
}

/// <summary>Raised when something asks a missing engine to change a transfer.</summary>
public sealed class DownloadEngineNotConfiguredException()
    : InvalidOperationException("No download engine is configured on this installation.")
{
    /// <summary>The code the interface answers with.</summary>
    public string Code => DownloadEngineModes.NotConfiguredCode;
}
