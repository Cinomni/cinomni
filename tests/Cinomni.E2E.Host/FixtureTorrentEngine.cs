using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;

namespace Cinomni.E2E.Host;

/// <summary>
/// The transfer engine of the test host. It "downloads" a scripted release by copying the media file the
/// fixtures step generated into the task's own folder, as a real engine writes <c>save path/name/file</c>,
/// and then reports progress and completion like one. Import, ffprobe and playback therefore work on a
/// real file; only the swarm is missing.
/// <para>
/// What it holds is kept in a file next to the storage roots, because the engine this stands for is a
/// separate process that survives a restart of the backend. A journey that restarts the host mid-transfer
/// must find the torrent still there, not an engine that forgot it.
/// </para>
/// <para>
/// Progress is time-driven by default (a transfer takes about <see cref="AutoDuration"/>). With the hold on,
/// nothing moves until the control surface advances it, which is how a journey stops at "half done".
/// </para>
/// </summary>
internal sealed class FixtureTorrentEngine : ITorrentEngine
{
    private const string InfoHashPrefix = "e2e-";

    private static readonly byte[] CheckpointMarker = [0x0C, 0x1A, 0x0E, 0x05];

    private readonly string _fixtures;
    private readonly string _stateFile;
    private readonly ConcurrentDictionary<string, Torrent> _torrents = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public FixtureTorrentEngine(string fixturesDirectory, string stateFile)
    {
        _fixtures = fixturesDirectory;
        _stateFile = stateFile;
        Load();
    }

    /// <summary>How long an unheld transfer takes from add to finished.</summary>
    public TimeSpan AutoDuration { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// While true, a transfer only moves when <see cref="Advance"/> moves it. Kept beside the torrents: the
    /// engine this stands for outlives a restart of the backend, and so does a swarm that is "stuck".
    /// </summary>
    public bool Hold
    {
        get => File.Exists(HoldFile);
        set
        {
            if (value)
            {
                File.WriteAllText(HoldFile, "1");
            }
            else if (File.Exists(HoldFile))
            {
                File.Delete(HoldFile);
            }
        }
    }

    private string HoldFile => _stateFile + ".hold";

    public int HeldCount => _torrents.Count;

    public int AddCount { get; private set; }

    public int ResumedAddCount { get; private set; }

    /// <summary>
    /// How often each release was asked for in this process, by its key in <see cref="World"/>: a second fetch of one
    /// title shows here, where the total also moves for a transfer another journey left behind.
    /// </summary>
    public IReadOnlyDictionary<string, int> AddsByRelease => _addsByRelease;

    private readonly ConcurrentDictionary<string, int> _addsByRelease = new(StringComparer.Ordinal);

    /// <summary>Files of the held torrents that are on disk right now.</summary>
    public int PayloadFileCount
    {
        get
        {
            lock (_gate)
            {
                return _torrents.Values.Sum(t => t.Files.Count(f => File.Exists(Path.Combine(t.SavePath, f.Relative))));
            }
        }
    }

    /// <summary>Deletes what the torrents wrote, keeping them listed, as a disk that lost its data would.</summary>
    public int LosePayload()
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var torrent in _torrents.Values)
            {
                var folder = Path.Combine(torrent.SavePath, torrent.Name);
                if (Directory.Exists(folder))
                {
                    removed += Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
                    Directory.Delete(folder, recursive: true);
                }
            }

            return removed;
        }
    }

    /// <summary>Drops every torrent and keeps the files, as an engine that starts again with nothing in it.</summary>
    public int Forget()
    {
        lock (_gate)
        {
            var forgotten = _torrents.Count;
            _torrents.Clear();
            Save();
            return forgotten;
        }
    }

    /// <summary>Sets what a torrent has given back since it finished; it goes into its next checkpoint.</summary>
    public void SetSeeded(string release, long uploaded, int seconds)
    {
        lock (_gate)
        {
            var torrent = _torrents[InfoHashPrefix + release];
            torrent.Uploaded = uploaded;
            torrent.SeedingSeconds = seconds;
            Save();
        }
    }

    /// <summary>Moves the transfers that are not paused, or only the one of the named release.</summary>
    public void Advance(double fraction, string? release = null)
    {
        lock (_gate)
        {
            foreach (var torrent in _torrents.Values.Where(t => !t.Paused && (release is null || t.InfoHash == InfoHashOf($"magnet:?xt=urn:btih:{release}"))))
            {
                torrent.Progress = Math.Min(1.0, torrent.Progress + fraction);
            }

            Save();
        }
    }

    public async Task<TorrentAdded> AddAsync(TorrentAddRequest request, CancellationToken cancellationToken = default)
    {
        AddCount++;
        var resumed = request.ResumeData is { Length: > 0 };
        var checkpoint = resumed ? CheckpointIn(request.ResumeData!) : null;
        var infoHash = resumed ? checkpoint?.InfoHash ?? string.Empty : InfoHashOf(request.DownloadUrl);
        if (infoHash.Length == 0)
        {
            return new TorrentAdded(string.Empty, string.Empty, false);
        }

        _addsByRelease.AddOrUpdate(infoHash[InfoHashPrefix.Length..], 1, (_, times) => times + 1);
        // Counted only when the checkpoint was read back as one this engine wrote.
        ResumedAddCount += resumed ? 1 : 0;

        if (_torrents.TryGetValue(infoHash, out var known))
        {
            return new TorrentAdded(infoHash, known.Name, resumed);
        }

        var key = KeyOf(request.DownloadUrl);
        var offer = World.Offers.FirstOrDefault(o => o.Candidate.Guid == key)
            ?? throw new InvalidOperationException($"The test world has no release for '{request.DownloadUrl}'.");
        var name = offer.Candidate.Title;
        // A single release is one file named like it; a pack is several, each under its own name.
        var parts = offer.Pack ?? [(name + offer.Extension, offer.Fixture)];
        // Written before the torrent is registered, so a status that says "finished" never precedes the files.
        var folder = Path.Combine(request.SavePath, name);
        if (!request.SeedOnly)
        {
            Directory.CreateDirectory(folder);
        }

        var files = new List<TorrentPart>();
        foreach (var (partName, fixture) in parts)
        {
            var source = Path.Combine(_fixtures, fixture + offer.Extension);
            if (!File.Exists(source))
            {
                throw new FileNotFoundException("The fixture for this release was not generated.", source);
            }

            // Seed-only the engine takes what is on disk and never writes; anything else fetches the file again.
            if (!request.SeedOnly)
            {
                await Task.Run(() => File.Copy(source, Path.Combine(folder, partName), overwrite: true), cancellationToken);
            }

            files.Add(new TorrentPart { Relative = $"{name}/{partName}", Size = new FileInfo(source).Length });
        }

        lock (_gate)
        {
            _torrents[infoHash] = new Torrent
            {
                InfoHash = infoHash,
                Name = name,
                SavePath = request.SavePath,
                Files = files,
                Size = files.Sum(f => f.Size),
                Progress = request.SeedOnly ? 1.0 : 0.0,
                Uploaded = checkpoint?.Uploaded ?? 0,
                SeedingSeconds = checkpoint?.SeedingSeconds ?? 0,
                StartedAt = DateTimeOffset.UtcNow,
            };
            Save();
        }

        return new TorrentAdded(infoHash, name, resumed);
    }

    public async IAsyncEnumerable<TorrentSnapshot> StreamStatusAsync(
        string infoHash,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_torrents.TryGetValue(infoHash, out var torrent))
            {
                yield break;
            }

            var snapshot = Snapshot(torrent);
            yield return snapshot;
            if (snapshot.IsFinished)
            {
                yield break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    public Task<TorrentSnapshot?> GetStatusAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult(_torrents.TryGetValue(infoHash, out var torrent) ? Snapshot(torrent) : null);

    public Task PauseAsync(string infoHash, CancellationToken cancellationToken = default)
    {
        Freeze(infoHash, paused: true);
        return Task.CompletedTask;
    }

    public Task ResumeAsync(string infoHash, CancellationToken cancellationToken = default)
    {
        Freeze(infoHash, paused: false);
        return Task.CompletedTask;
    }

    public Task SetFilePrioritiesAsync(
        string infoHash,
        IReadOnlyDictionary<int, FilePriorityLevel> priorities,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<TorrentFileInfo>> ListFilesAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TorrentFileInfo>>(
            _torrents.TryGetValue(infoHash, out var torrent)
                ? [.. torrent.Files.Select((f, i) => new TorrentFileInfo(i, f.Relative, f.Size, FilePriorityLevel.Normal))]
                : []);

    public Task<byte[]?> SaveResumeDataAsync(string infoHash, CancellationToken cancellationToken = default) =>
        Task.FromResult<byte[]?>(
            _torrents.TryGetValue(infoHash, out var torrent)
                ? [.. CheckpointMarker, .. JsonSerializer.SerializeToUtf8Bytes(new Checkpoint(infoHash, torrent.Uploaded, torrent.SeedingSeconds))]
                : null);

    public Task RemoveAsync(string infoHash, bool deleteFiles, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_torrents.TryRemove(infoHash, out var torrent) && deleteFiles)
            {
                var folder = Path.Combine(torrent.SavePath, torrent.Name);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }

            Save();
        }

        return Task.CompletedTask;
    }

    /// <summary>The test host configures no tunnel; "verified" keeps an unrelated journey from failing on it.</summary>
    public Task<TunnelObservation> ObserveTunnelAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new TunnelObservation(
            TunnelDevice: string.Empty, TunnelUp: true, DefaultRouteViaTunnel: true, EgressIdentityMatches: true,
            TunnelObservation.VerifiedReason, Policy: string.Empty, SessionHeld: false, DateTimeOffset.UtcNow));

    private TorrentSnapshot Snapshot(Torrent torrent)
    {
        var progress = torrent.Progress;
        if (!Hold && !torrent.Paused)
        {
            var elapsed = DateTimeOffset.UtcNow - torrent.StartedAt;
            progress = Math.Max(progress, Math.Min(1.0, elapsed / AutoDuration));
        }

        var finished = progress >= 1.0;
        return new TorrentSnapshot(
            torrent.InfoHash, torrent.Name, finished ? "seeding" : "downloading", progress,
            TotalDone: (long)(torrent.Size * progress), TotalWanted: torrent.Size,
            DownloadRate: finished || torrent.Paused ? 0 : 1_000_000, UploadRate: 0, NumPeers: 1, NumSeeds: 1,
            finished, Error: null, torrent.Uploaded, AllTimeDownload: (long)(torrent.Size * progress),
            torrent.SeedingSeconds, torrent.Paused);
    }

    private void Freeze(string infoHash, bool paused)
    {
        lock (_gate)
        {
            if (_torrents.TryGetValue(infoHash, out var torrent))
            {
                // What the torrent had reached is kept, so a resume continues rather than restarts.
                torrent.Progress = Snapshot(torrent).Progress;
                torrent.Paused = paused;
                torrent.StartedAt = DateTimeOffset.UtcNow - AutoDuration * torrent.Progress;
                Save();
            }
        }
    }

    private static string KeyOf(string downloadUrl) => downloadUrl[(downloadUrl.LastIndexOf(':') + 1)..];

    private static string InfoHashOf(string downloadUrl) => InfoHashPrefix + KeyOf(downloadUrl);

    private static Checkpoint? CheckpointIn(byte[] resumeData) =>
        resumeData.Length > CheckpointMarker.Length && resumeData.Take(CheckpointMarker.Length).SequenceEqual(CheckpointMarker)
            ? JsonSerializer.Deserialize<Checkpoint>(resumeData.AsSpan(CheckpointMarker.Length))
            : null;

    private void Load()
    {
        if (!File.Exists(_stateFile))
        {
            return;
        }

        foreach (var torrent in JsonSerializer.Deserialize<List<Torrent>>(File.ReadAllText(_stateFile)) ?? [])
        {
            _torrents[torrent.InfoHash] = torrent;
        }
    }

    private void Save() => File.WriteAllText(_stateFile, JsonSerializer.Serialize(_torrents.Values.ToList()));

    /// <summary>What a checkpoint says: which torrent it is and what it had given back.</summary>
    private sealed record Checkpoint(string InfoHash, long Uploaded, int SeedingSeconds);

    private sealed class TorrentPart
    {
        public string Relative { get; set; } = string.Empty;

        public long Size { get; set; }
    }

    private sealed class Torrent
    {
        public string InfoHash { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string SavePath { get; set; } = string.Empty;

        public List<TorrentPart> Files { get; set; } = [];

        public long Size { get; set; }

        public double Progress { get; set; }

        public bool Paused { get; set; }

        public long Uploaded { get; set; }

        public int SeedingSeconds { get; set; }

        public DateTimeOffset StartedAt { get; set; }
    }
}
