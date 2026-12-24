using Cinomni.Import.Files;

namespace Cinomni.E2E.Host;

/// <summary>Whether library walks hold still part of the way. Flipped by the control surface; in memory only, so a new process starts free.</summary>
internal sealed class WalkSwitch
{
    private volatile bool _stalled;
    private int _waiting;

    public bool Stalled => _stalled;

    /// <summary>How many walks are standing still right now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    public void Set(bool stalled) => _stalled = stalled;

    public async Task HoldWhileStalledAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            while (_stalled)
            {
                await Task.Delay(50, cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}

/// <summary>
/// The real reader, except that a walk can be made to stand still after its first entries. It gives a
/// journey a scan that is certainly still running when the host goes away, which a fast disk never would.
/// </summary>
internal sealed class StallingLibraryFileReader(LocalLibraryFileReader inner, WalkSwitch walks) : ILibraryFileReader
{
    private const int EntriesBeforeStalling = 5;

    public LibraryFolderSight LookAtFolder(string path) => inner.LookAtFolder(path);

    public IEnumerable<LibraryEntry> Walk(LibraryWalk walk, CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var entry in inner.Walk(walk, cancellationToken))
        {
            if (++count == EntriesBeforeStalling && walks.Stalled)
            {
                walks.HoldWhileStalledAsync(cancellationToken).GetAwaiter().GetResult();
            }

            yield return entry;
        }
    }

    public LibraryFileSight LookAtFile(string fullPath) => inner.LookAtFile(fullPath);

    public Task<string?> FingerprintAsync(string fullPath, CancellationToken cancellationToken = default) =>
        inner.FingerprintAsync(fullPath, cancellationToken);

    public Task<byte[]?> ReadSmallFileAsync(string fullPath, int maxBytes, CancellationToken cancellationToken = default) =>
        inner.ReadSmallFileAsync(fullPath, maxBytes, cancellationToken);

    public IReadOnlyList<string> ListFolders(string path, int limit) => inner.ListFolders(path, limit);
}
