using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Messaging;
using Cinomni.Downloads.Persistence;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The files of a download whose import an administrator discarded, over a real PostgreSQL and a real
/// folder: what is still owed to the swarm is given back first, nothing outside the staging folder is ever
/// touched, and hearing of it twice changes nothing.
/// </summary>
public sealed class DiscardedFilesTests : IAsyncLifetime
{
    private const string Name = "Test.Movie.2024.1080p.BluRay.x264";

    private readonly FakeTorrentEngine _engine = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-discarded", Guid.NewGuid().ToString("N"));
    private ServiceProvider _provider = null!;

    private string Staging => Path.Combine(_root, "staging");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Staging);
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_downloads_discarded",
            _engine,
            services => services.AddSingleton(new SidecarOptions { StagingPath = Staging }));
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Files_that_are_still_owed_to_the_swarm_go_when_the_seeding_rule_is_met()
    {
        // Arrange
        var task = await ArrangeFinishedAsync(uploaded: 10);

        // Act — the news, and the same news again.
        var discarded = new ImportDiscarded(Uuid7.New(), task.Id);
        await DeliverAsync(discarded);
        await DeliverAsync(discarded);

        // Assert — it seeds on, and says what will happen.
        var seeding = await GetTaskAsync(task.Id);
        Assert.Equal(DownloadState.Seeding, seeding.State);
        Assert.Single(seeding.History, line => line.Trigger == "FilesDiscarded");
        Assert.Empty(_engine.Removed);
        Assert.True((await SummaryAsync(task.Id)).DeletesFilesAfterSeeding);

        // Act — the rule is met.
        await ApplyAsync(uploaded: 100);

        var ended = await GetTaskAsync(task.Id);
        Assert.Equal((DownloadState.Removed, "SeedingDone"), (ended.State, ended.History[^1].Trigger));
        Assert.Equal([(task.InfoHash!, true)], _engine.Removed);
    }

    [Fact]
    public async Task Files_nothing_has_to_be_seeded_from_go_at_once()
    {
        // Without a rule that ends there is no moment to wait for.
        var task = await ArrangeFinishedAsync(uploaded: 10, SeedingPolicy.Unbounded);

        await DeliverAsync(new ImportDiscarded(Uuid7.New(), task.Id));

        Assert.Equal(DownloadState.Removed, (await GetTaskAsync(task.Id)).State);
        Assert.Equal([(task.InfoHash!, true)], _engine.Removed);
    }

    [Fact]
    public async Task What_a_download_that_stopped_seeding_left_behind_is_deleted_from_disk()
    {
        var task = await ArrangeFinishedAsync(uploaded: 100);
        Assert.Equal(DownloadState.Removed, (await GetTaskAsync(task.Id)).State);
        var content = Leave(task);
        var neighbour = Path.Combine(Staging, "another download");
        Directory.CreateDirectory(neighbour);

        await DeliverAsync(new ImportDiscarded(Uuid7.New(), task.Id));
        await DeliverAsync(new ImportDiscarded(Uuid7.New(), task.Id));

        Assert.False(Directory.Exists(content));
        Assert.False(Directory.Exists(task.SavePath));
        Assert.True(Directory.Exists(neighbour));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../outside")]
    public async Task A_path_that_is_not_inside_the_staging_folder_is_never_deleted(string relative)
    {
        // The name came from the torrent, and a restored row can hold anything.
        var task = await ArrangeFinishedAsync(uploaded: 100);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "family.txt"), "theirs");
        await UpdateAsync(task.Id, Path.Combine(Staging, relative));

        await DeliverAsync(new ImportDiscarded(Uuid7.New(), task.Id));

        Assert.True(Directory.Exists(Staging));
        Assert.True(File.Exists(Path.Combine(outside, "family.txt")));
    }

    [Fact]
    public async Task Files_another_download_still_seeds_are_left_alone()
    {
        // Arrange — the same torrent, finished once for each of two goals.
        var first = await ArrangeFinishedAsync(uploaded: 100);
        var second = await ArrangeFinishedAsync(uploaded: 10);
        await UpdateAsync(second.Id, first.ContentPath!);
        var content = Leave(first);

        await DeliverAsync(new ImportDiscarded(Uuid7.New(), first.Id));

        Assert.True(Directory.Exists(content));
        Assert.DoesNotContain(_engine.Removed, removed => removed.DeleteFiles);
    }

    [Fact]
    public async Task Removing_one_of_two_downloads_of_the_same_torrent_ends_only_that_one()
    {
        // Arrange — the same torrent, finished once for each of two goals, and both still seed it.
        _engine.PinInfoHash = true;
        var first = await ArrangeFinishedAsync(uploaded: 10);
        var second = await ArrangeFinishedAsync(uploaded: 10);
        Assert.Equal((first.InfoHash, first.SavePath), (second.InfoHash, second.SavePath));

        // Act
        await RemoveAsync(second.Id);

        // Assert — the torrent and its files are the first one's, which goes on and ends by its own rule.
        Assert.Empty(_engine.Removed);
        var ended = await GetTaskAsync(second.Id);
        Assert.Equal(DownloadState.Removed, ended.State);
        Assert.NotNull(ended.History[^1].Note);
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(first.Id)).State);

        await ApplyAsync(uploaded: 100);

        Assert.Equal("SeedingDone", (await GetTaskAsync(first.Id)).History[^1].Trigger);
        Assert.Equal([(first.InfoHash!, false)], _engine.Removed);
    }

    [Fact]
    public async Task Removing_the_last_download_of_a_shared_torrent_takes_the_files_with_it()
    {
        _engine.PinInfoHash = true;
        var first = await ArrangeFinishedAsync(uploaded: 10);
        var second = await ArrangeFinishedAsync(uploaded: 10);

        await RemoveAsync(first.Id);
        await RemoveAsync(second.Id);

        Assert.Equal([(first.InfoHash!, true)], _engine.Removed);
    }

    [Fact]
    public async Task Removing_a_failed_download_whose_release_was_downloaded_again_leaves_the_second_one_alone()
    {
        // Arrange — the first fails half-way and its torrent leaves the engine; the second gets it whole.
        _engine.PinInfoHash = true;
        var first = await ArrangeFailedAsync();
        var second = await ArrangeFinishedAsync(uploaded: 10);
        var content = Leave(second);
        _engine.Removed.Clear();

        // Act
        await RemoveAsync(first.Id);

        // Assert
        Assert.Empty(_engine.Removed);
        Assert.True(Directory.Exists(content));
        Assert.Equal(DownloadState.Removed, (await GetTaskAsync(first.Id)).State);
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(second.Id)).State);
    }

    [Fact]
    public async Task Removing_a_failed_download_deletes_what_it_left_in_its_own_folder_and_asks_the_engine_for_nothing()
    {
        var failed = await ArrangeFailedAsync();
        Directory.CreateDirectory(Path.Combine(failed.SavePath, Name));
        await File.WriteAllTextAsync(Path.Combine(failed.SavePath, Name, "film.mkv"), "half of it");
        var neighbour = Path.Combine(Staging, "films");
        Directory.CreateDirectory(neighbour);
        _engine.Removed.Clear();

        await RemoveAsync(failed.Id);

        Assert.Empty(_engine.Removed);
        Assert.False(Directory.Exists(failed.SavePath));
        Assert.True(Directory.Exists(neighbour));
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("staging")]
    [InlineData("staging/../outside")]
    public async Task A_usenet_download_never_deletes_a_folder_that_is_not_inside_staging(string recorded)
    {
        // The folder is one Cinomni names itself, but a restored or edited row can hold anything.
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "family.txt"), "theirs");
        var task = DownloadTask.Create(
            Uuid7.New(), Uuid7.New(), Uuid7.New(), Uuid7.New(), "guid", "https://indexer.example/1.nzb",
            Path.Combine(_root, recorded), SeedingPolicy.Unbounded, DateTimeOffset.UtcNow, protocol: "Usenet");
        await using (var scope = _provider.CreateAsyncScope())
        {
            var downloads = scope.ServiceProvider.GetRequiredService<DownloadsDbContext>();
            downloads.Tasks.Add(task);
            await downloads.SaveChangesAsync();
        }

        await RemoveAsync(task.Id);

        Assert.True(File.Exists(Path.Combine(outside, "family.txt")));
        Assert.True(Directory.Exists(Staging));
        var removed = await GetTaskAsync(task.Id);
        Assert.Equal(DownloadState.Removed, removed.State);
        Assert.NotNull(removed.History[^1].Note);
    }

    [Fact]
    public async Task A_staging_folder_that_is_away_leaves_the_deletion_to_be_tried_again()
    {
        var task = await ArrangeFinishedAsync(uploaded: 100);
        Leave(task);
        var away = Path.Combine(_root, "unplugged");
        Directory.Move(Staging, away);

        await DeliverAsync(new ImportDiscarded(Uuid7.New(), task.Id));
        await using (var scope = _provider.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<Operations.Persistence.OperationsDbContext>();
            var command = await operations.Commands.SingleAsync(c => c.CommandType == DownloadCommandNames.DiscardFiles);
            Assert.Equal("Queued", command.State);
        }

        // Back on time for one of the tries.
        Directory.Move(away, Staging);
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().DiscardFilesAsync(new DownloadTaskId(task.Id));
        }

        Assert.False(Directory.Exists(task.SavePath));
    }

    [Fact]
    public async Task A_download_nobody_knows_any_more_is_nothing_to_do()
    {
        await DeliverAsync(new ImportDiscarded(Uuid7.New(), Uuid7.New()));

        Assert.Empty(_engine.Removed);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private async Task<DownloadTask> ArrangeFinishedAsync(long uploaded, SeedingPolicy? policy = null)
    {
        var targetId = Uuid7.New();
        Guid attemptId;
        await using (var scope = _provider.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>();
            await commands.CreateIntentAsync(targetId, Uuid7.New(), "All");
            await commands.SelectCandidateAsync(Uuid7.New(), targetId, $"guid-{targetId}", "magnet:?xt=urn:btih:g1");
            var query = scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>();
            var intent = await query.GetByTargetAsync(targetId);
            attemptId = (await query.GetAsync(intent!.Id.Value))!.Attempts.Single().Id.Value;
        }

        await DrainAsync();
        Guid id;
        await using (var scope = _provider.CreateAsyncScope())
        {
            var downloads = scope.ServiceProvider.GetRequiredService<DownloadsDbContext>();
            var task = await downloads.Tasks.SingleAsync(t => t.AttemptId == attemptId);
            id = task.Id;
            if (policy is not null)
            {
                task.ApplySeedingPolicy(policy, DateTimeOffset.UtcNow);
                await downloads.SaveChangesAsync();
            }
        }

        await ApplyAsync(uploaded);
        return await GetTaskAsync(id);
    }

    private async Task<DownloadTask> ArrangeFailedAsync()
    {
        var attemptId = Uuid7.New();
        await using (var scope = _provider.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<DownloadService>();
            await service.AddDownloadAsync(attemptId, Uuid7.New(), Uuid7.New(), Uuid7.New(), "guid", "magnet:?xt=urn:btih:g1");
            await service.ApplyStatusAsync(
                _engine.NextInfoHash, FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "downloading", Name, error: "file too short"));
        }

        await using var reading = _provider.CreateAsyncScope();
        var task = await reading.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .SingleAsync(t => t.AttemptId == attemptId);
        Assert.Equal(DownloadState.Error, task.State);
        return task;
    }

    /// <summary>Removes a download as an administrator does, with its files.</summary>
    private async Task RemoveAsync(Guid id)
    {
        await using var scope = _provider.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<DownloadService>()
            .RemoveAsync(new DownloadTaskId(id), deleteFiles: true));
    }

    private async Task ApplyAsync(long uploaded)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadService>().ApplyStatusAsync(
            _engine.NextInfoHash,
            FakeTorrentEngine.Snapshot(
                _engine.NextInfoHash, "seeding", Name, progress: 1, isFinished: true, allTimeUpload: uploaded, allTimeDownload: 100));
    }

    /// <summary>Puts on disk what the download left there, and returns its folder.</summary>
    private static string Leave(DownloadTask task)
    {
        Directory.CreateDirectory(task.ContentPath!);
        File.WriteAllText(Path.Combine(task.ContentPath!, "film.mkv"), "bytes");
        return task.ContentPath!;
    }

    private async Task UpdateAsync(Guid id, string contentPath)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .Where(t => t.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.ContentPath, contentPath));
    }

    private async Task DeliverAsync(ImportDiscarded domainEvent)
    {
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEventHandler<ImportDiscarded>>().HandleAsync(domainEvent);
        }

        await DrainAsync();
    }

    private async Task<DownloadTask> GetTaskAsync(Guid id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .Include(t => t.History.OrderBy(h => h.Seq))
            .SingleAsync(t => t.Id == id);
    }

    private async Task<DownloadTaskSummary> SummaryAsync(Guid id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IDownloadQuery>().GetAsync(new DownloadTaskId(id)))!.Task;
    }

    private async Task DrainAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        while (await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync()
            + await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync() > 0)
        {
        }
    }
}
