using System.Net;
using System.Text;
using System.Text.Json;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// A qBittorrent the household uses as well, over a real PostgreSQL and a client that keeps real files:
/// which of its torrents Cinomni takes for its own, and that nothing it did not put there itself is ever
/// removed from the client or from the disk.
/// </summary>
public sealed class SharedClientTests : IAsyncLifetime
{
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string Magnet = "magnet:?xt=urn:btih:" + Hash;
    private const string Name = "Some.Film.2024.1080p";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-shared-client", Guid.NewGuid().ToString("N"));
    private readonly SharedClient _client = new();
    private ServiceProvider _provider = null!;

    private string Staging => Path.Combine(_root, "downloads");

    private string TheirFolder => Path.Combine(_root, "media", "films");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Staging);
        var engine = new QbittorrentWebEngine(
            new HttpClient(_client) { BaseAddress = new Uri("http://qbittorrent:8080/api/v2/") },
            new NoHttpClients(),
            new QbittorrentOptions { BaseAddress = "http://qbittorrent:8080" },
            new QbittorrentSession(),
            new TunnelOptions(),
            NullLogger<QbittorrentWebEngine>.Instance);
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_downloads_shared_client",
            new FakeTorrentEngine(),
            services =>
            {
                services.AddSingleton(new SidecarOptions { StagingPath = Staging });
                services.AddSingleton<ITorrentEngine>(engine);
            });
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    // -- which torrents are taken over -----------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("films")]
    public async Task A_torrent_the_household_added_is_not_taken_over_even_inside_the_downloads_folder(string folder)
    {
        // The guide has both programs use one folder, so this is where the client saves by default.
        var film = _client.Hold(Hash, Name, Path.Combine(Staging, folder));

        var refused = await Assert.ThrowsAsync<HandOffException>(() => GrabAsync(Uuid7.New()));

        Assert.Equal(DownloadFailureCodes.HeldElsewhere, refused.Failure.Code);
        Assert.Empty(await TasksAsync());
        Assert.Empty(_client.Deletions);
        Assert.True(File.Exists(film));
    }

    [Fact]
    public async Task An_add_that_was_cut_off_before_it_was_written_down_finds_its_torrent_again()
    {
        // Arrange — the client took the torrent and Cinomni stopped before the task was committed.
        var attemptId = Uuid7.New();
        _client.Hold(Hash, Name, Path.Combine(Staging, attemptId.ToString()));

        await GrabAsync(attemptId);

        var task = Assert.Single(await TasksAsync());
        Assert.Equal((Hash, Path.Combine(Staging, attemptId.ToString())), (task.InfoHash, task.SavePath));
    }

    [Fact]
    public async Task A_release_grabbed_again_follows_the_download_that_still_seeds_it()
    {
        var first = await ArrangeSeedingAsync();

        await GrabAsync(Uuid7.New());

        var second = Assert.Single(await TasksAsync(), t => t.Id != first.Id);
        Assert.Equal(first.SavePath, second.SavePath);
    }

    [Fact]
    public async Task A_download_of_an_earlier_version_that_saved_into_the_shared_folder_is_followed_but_its_files_are_not_deleted()
    {
        // Such a row looks the same whether Cinomni added the torrent or found it there, so its files stay.
        var film = _client.Hold(Hash, Name, Staging);
        await RecordAsync(Staging, DownloadState.Seeding);

        await GrabAsync(Uuid7.New());
        var tasks = await TasksAsync();
        Assert.Equal(2, tasks.Count);
        Assert.All(tasks, task => Assert.Equal(Staging, task.SavePath));

        foreach (var task in tasks)
        {
            Assert.True(await RemoveAsync(task.Id, deleteFiles: true));
        }

        Assert.True(File.Exists(film));
    }

    [Theory]
    [InlineData(DownloadState.Error)]
    [InlineData(DownloadState.Removed)]
    public async Task A_download_that_ended_proves_nothing_about_a_torrent_found_later(DownloadState ended)
    {
        _client.Hold(Hash, Name, Staging);
        await RecordAsync(Staging, ended);

        await Assert.ThrowsAsync<HandOffException>(() => GrabAsync(Uuid7.New()));
    }

    [Fact]
    public async Task A_download_on_record_that_did_not_put_the_torrent_there_proves_nothing_either()
    {
        // An earlier version took the household's torrent over and recorded a folder nothing was written to.
        _client.Hold(Hash, Name, TheirFolder);
        await RecordAsync(Path.Combine(Staging, Uuid7.New().ToString()), DownloadState.Seeding);

        await Assert.ThrowsAsync<HandOffException>(() => GrabAsync(Uuid7.New()));
    }

    // -- what a removal takes with it ------------------------------------------------------------

    [Fact]
    public async Task Removing_a_download_with_its_files_deletes_what_cinomni_downloaded()
    {
        var task = await ArrangeSeedingAsync();

        Assert.True(await RemoveAsync(task.Id, deleteFiles: true));

        Assert.Equal([(Hash, true)], _client.Deletions);
        Assert.False(Directory.Exists(Path.Combine(task.SavePath, Name)));
    }

    [Fact]
    public async Task Removing_a_title_leaves_the_torrent_the_household_added_after_the_download_failed()
    {
        // Arrange — the download fails half-way, and somebody adds the torrent to their own folder.
        var goal = Uuid7.New();
        var failed = await ArrangeFailedAsync(goal);
        var film = _client.Hold(Hash, Name, TheirFolder);
        _client.Deletions.Clear();

        // Act — the title goes, "with its files".
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().RemoveForGoalAsync(goal, deleteFiles: true);
        }

        // Assert — theirs stays, in the client and on disk; what the failed download left goes.
        Assert.Empty(_client.Deletions);
        Assert.True(File.Exists(film));
        Assert.Equal(DownloadState.Removed, (await GetAsync(failed.Id)).State);
        Assert.False(Directory.Exists(failed.SavePath));
    }

    [Fact]
    public async Task Removing_a_failed_download_leaves_its_folder_to_a_torrent_somebody_put_back_into_it()
    {
        var failed = await ArrangeFailedAsync(Uuid7.New());
        var film = _client.Hold(Hash, Name, failed.SavePath);
        _client.Deletions.Clear();

        Assert.True(await RemoveAsync(failed.Id, deleteFiles: true));

        Assert.Empty(_client.Deletions);
        Assert.True(File.Exists(film));
        Assert.NotNull((await GetAsync(failed.Id)).History[^1].Note);
    }

    [Fact]
    public async Task Removing_a_download_whose_torrent_now_saves_elsewhere_leaves_it_and_says_so()
    {
        var task = await ArrangeSeedingAsync();
        var film = _client.Hold(Hash, Name, TheirFolder);

        Assert.True(await RemoveAsync(task.Id, deleteFiles: true));

        Assert.Empty(_client.Deletions);
        Assert.True(File.Exists(film));
        var removed = await GetAsync(task.Id);
        Assert.Equal(DownloadState.Removed, removed.State);
        Assert.Contains("another folder", removed.History[^1].Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_torrent_an_earlier_version_took_over_stays_when_its_seeding_rule_is_met(bool discarded)
    {
        var film = _client.Hold(Hash, Name, Path.Combine(Staging, "films"), uploaded: 10);
        var id = await RecordAsync(Path.Combine(Staging, Uuid7.New().ToString()), DownloadState.Seeding);
        if (discarded)
        {
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DownloadService>().DiscardFilesAsync(new DownloadTaskId(id));
        }

        _client.Hold(Hash, Name, Path.Combine(Staging, "films"), uploaded: 100);
        await ObserveAsync();

        Assert.Empty(_client.Deletions);
        Assert.True(File.Exists(film));
        var ended = await GetAsync(id);
        Assert.Equal(DownloadState.Removed, ended.State);
        Assert.Contains("another folder", ended.History[^1].Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_torrent_an_earlier_version_took_over_stays_when_its_download_fails()
    {
        _client.Hold(Hash, Name, TheirFolder, state: "missingFiles");
        var id = await RecordAsync(Path.Combine(Staging, Uuid7.New().ToString()), DownloadState.Downloading);

        await ObserveAsync();

        Assert.Equal(DownloadState.Error, (await GetAsync(id)).State);
        Assert.Empty(_client.Deletions);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private async Task GrabAsync(Guid attemptId, Guid? intentId = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadService>().AddDownloadAsync(
            attemptId, intentId ?? Uuid7.New(), Uuid7.New(), Uuid7.New(), "guid", Magnet);
    }

    /// <summary>A download Cinomni added itself, finished and still seeding.</summary>
    private async Task<DownloadTask> ArrangeSeedingAsync()
    {
        var attemptId = Uuid7.New();
        await GrabAsync(attemptId);
        _client.Hold(Hash, Name, Path.Combine(Staging, attemptId.ToString()), uploaded: 10);
        await ObserveAsync();
        var task = Assert.Single(await TasksAsync());
        Assert.Equal(DownloadState.Seeding, task.State);
        return task;
    }

    /// <summary>A download Cinomni added itself that failed with part of it on disk.</summary>
    private async Task<DownloadTask> ArrangeFailedAsync(Guid intentId)
    {
        var attemptId = Uuid7.New();
        await GrabAsync(attemptId, intentId);
        _client.Hold(Hash, Name, Path.Combine(Staging, attemptId.ToString()), state: "error");
        await ObserveAsync();
        var task = Assert.Single(await TasksAsync());
        Assert.Equal(DownloadState.Error, task.State);
        Assert.Equal([(Hash, false)], _client.Deletions);
        Assert.True(Directory.Exists(task.SavePath));
        return task;
    }

    /// <summary>A row as another version of Cinomni left it.</summary>
    private async Task<Guid> RecordAsync(string savePath, DownloadState state)
    {
        var now = DateTimeOffset.UtcNow;
        var task = DownloadTask.Create(
            Uuid7.New(), Uuid7.New(), Uuid7.New(), Uuid7.New(), "guid", Magnet, savePath,
            new TransferOptions().DefaultSeedingPolicy, now);
        task.OnAdded(Hash, Name, now);
        task.MarkDownloading(now);
        switch (state)
        {
            case DownloadState.Seeding:
                task.MarkCompleted($"{savePath}/{Name}", now);
                task.MarkSeeding(now);
                break;
            case DownloadState.Error:
                task.Fail("It failed.", now);
                break;
            case DownloadState.Removed:
                task.Remove(now);
                break;
        }

        await using var scope = _provider.CreateAsyncScope();
        var downloads = scope.ServiceProvider.GetRequiredService<DownloadsDbContext>();
        downloads.Tasks.Add(task);
        await downloads.SaveChangesAsync();
        return task.Id;
    }

    private async Task ObserveAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<ITorrentEngine>().GetStatusAsync(Hash);
        await scope.ServiceProvider.GetRequiredService<DownloadService>().ApplyStatusAsync(Hash, snapshot!);
    }

    private async Task<bool> RemoveAsync(Guid id, bool deleteFiles)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadService>().RemoveAsync(new DownloadTaskId(id), deleteFiles);
    }

    private async Task<DownloadTask> GetAsync(Guid id) => (await TasksAsync()).Single(t => t.Id == id);

    private async Task<List<DownloadTask>> TasksAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .Include(t => t.History.OrderBy(h => h.Seq))
            .OrderBy(t => t.CreatedAt)
            .ToListAsync();
    }

    /// <summary>
    /// The part of the Web API Cinomni uses, over torrents that have a file on disk: a removal with files
    /// deletes them from wherever the torrent saves, as the real client does.
    /// </summary>
    private sealed class SharedClient : HttpMessageHandler
    {
        private readonly Dictionary<string, Held> _torrents = [];

        public List<(string InfoHash, bool DeleteFiles)> Deletions { get; } = [];

        /// <summary>Makes the client hold a torrent in this folder, with its file, and returns the file.</summary>
        public string Hold(string infoHash, string name, string savePath, string state = "uploading", long uploaded = 0)
        {
            _torrents[infoHash] = new Held(name, savePath, state, uploaded);
            var file = Path.Combine(savePath, name, "film.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "bytes");
            return file;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath.Replace("/api/v2/", string.Empty, StringComparison.Ordinal))
            {
                case "auth/login":
                    var login = Answer("Ok.");
                    login.Headers.Add("Set-Cookie", "SID=session; HttpOnly");
                    return login;

                case "torrents/add":
                    var fields = new Dictionary<string, string>();
                    foreach (var part in (MultipartFormDataContent)request.Content!)
                    {
                        fields[part.Headers.ContentDisposition!.Name!.Trim('"')] = await part.ReadAsStringAsync(cancellationToken);
                    }

                    _torrents[TorrentInfoHash.FromMagnet(fields["urls"])!] = new Held(Name, fields["savepath"], "downloading", 0);
                    return Answer("Ok.");

                case "torrents/info":
                    var hash = request.RequestUri.Query.Split("hashes=")[1];
                    return Answer(JsonSerializer.Serialize(_torrents.TryGetValue(hash, out var held) ? [Describe(hash, held)] : Array.Empty<object>()));

                case "torrents/files":
                    return Answer("[]");

                case "torrents/delete":
                    var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                        .Select(pair => pair.Split('=')).ToDictionary(pair => pair[0], pair => pair[1]);
                    var deleteFiles = form["deleteFiles"] == "true";
                    Deletions.Add((form["hashes"], deleteFiles));
                    if (_torrents.Remove(form["hashes"], out var removed) && deleteFiles
                        && Directory.Exists(Path.Combine(removed.SavePath, removed.Name)))
                    {
                        Directory.Delete(Path.Combine(removed.SavePath, removed.Name), recursive: true);
                    }

                    return Answer(string.Empty);

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static object Describe(string hash, Held held) => new
        {
            hash,
            name = held.Name,
            state = held.State,
            progress = held.State == "uploading" ? 1.0 : 0.5,
            save_path = held.SavePath,
            total_size = 5,
            downloaded = 100,
            uploaded = held.Uploaded,
        };

        private static HttpResponseMessage Answer(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed record Held(string Name, string SavePath, string State, long Uploaded);
    }

    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No .torrent should be fetched here.");
    }
}
