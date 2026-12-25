using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// An upgrade recreates the sidecar, and a recreated sidecar holds no torrent. A finished download was
/// then closed as <c>SeedingLost</c>, so every upgrade ended seeding. It now goes back to seeding — only
/// seeding: the engine is asked to add it seed-only, so a piece no longer on disk is never fetched — when
/// it has a checkpoint and every file it wants is still on disk at its size. Against a real PostgreSQL,
/// with real files in a staging folder and a scripted engine.
/// </summary>
public sealed class SeedingAfterRestartTests : IAsyncLifetime
{
    private const string MoviePath = "Test.Movie.2024.1080p.BluRay.x264/Test.Movie.2024.1080p.BluRay.x264.mkv";
    private const string SamplePath = "Test.Movie.2024.1080p.BluRay.x264/Sample/sample.mkv";
    private const int MovieSize = 4096;

    private readonly FakeTorrentEngine _engine = new() { PinInfoHash = true };
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "cinomni-reseed", Guid.NewGuid().ToString("N"));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_staging);
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_downloads_reseed",
            _engine,
            configure: services => services.AddSingleton(new SidecarOptions { StagingPath = _staging }));
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Directory.Delete(_staging, recursive: true);
    }

    [Fact]
    public async Task A_seeding_download_the_engine_lost_goes_back_to_seeding_what_is_on_disk()
    {
        // Arrange — seeding, checkpointed, its file on disk; then the sidecar is recreated.
        var (attemptId, infoHash) = await ArrangeSeedingAsync();
        await WriteAsync(attemptId, MoviePath, MovieSize);
        _engine.Lose(infoHash);
        var addsBefore = _engine.Adds.Count;

        // Act
        await SaveCheckpointsAsync();

        // Assert — added back seed-only, from its checkpoint, into its own folder, and still seeding.
        Assert.Equal(addsBefore + 1, _engine.Adds.Count);
        var add = _engine.Adds.Last();
        Assert.True(add.SeedOnly);
        Assert.Equal(_engine.ResumeBlob, add.ResumeData);
        Assert.Equal($"{_staging}/{attemptId}", add.SavePath);
        var task = await GetTaskAsync(attemptId);
        Assert.Equal(DownloadState.Seeding, task!.State);
        Assert.Equal("SeedingResumed", task.History[^1].Trigger);
        Assert.DoesNotContain(task.History, h => h.Trigger == "SeedingLost");
    }

    [Fact]
    public async Task Once_back_it_is_seeded_like_before_and_not_added_again()
    {
        var (attemptId, infoHash) = await ArrangeSeedingAsync();
        await WriteAsync(attemptId, MoviePath, MovieSize);
        _engine.Lose(infoHash);
        await SaveCheckpointsAsync();
        var adds = _engine.Adds.Count;

        // The engine holds it again and reports it seeding.
        _engine.ScriptStream(infoHash, FakeTorrentEngine.Snapshot(infoHash, "seeding", progress: 1.0, isFinished: true));
        await SaveCheckpointsAsync();
        await SaveCheckpointsAsync();

        Assert.Equal(adds, _engine.Adds.Count);
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(attemptId))!.State);
    }

    [Fact]
    public async Task A_seeding_download_whose_file_is_gone_is_closed_instead_of_fetched_again()
    {
        var (attemptId, infoHash) = await ArrangeSeedingAsync();
        await WriteAsync(attemptId, MoviePath, MovieSize / 2); // cut short since it finished
        _engine.Lose(infoHash);
        var adds = _engine.Adds.Count;

        await SaveCheckpointsAsync();
        await SaveCheckpointsAsync(); // a second pass finds nothing left to do

        var task = await GetTaskAsync(attemptId);
        Assert.Equal(DownloadState.Removed, task!.State);
        Assert.Single(task.History, h => h.Trigger == "SeedingLost");
        Assert.Equal(adds, _engine.Adds.Count);
    }

    [Fact]
    public async Task A_file_the_download_never_wanted_need_not_be_on_disk()
    {
        // The sample was deselected before the download, so it was never written; that is no reason
        // to stop seeding the film.
        var (attemptId, infoHash) = await ArrangeSeedingAsync(sampleSkipped: true);
        await WriteAsync(attemptId, MoviePath, MovieSize);
        _engine.Lose(infoHash);

        await SaveCheckpointsAsync();

        Assert.True(_engine.Adds.Last().SeedOnly);
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(attemptId))!.State);
    }

    [Fact]
    public async Task A_torrent_back_on_disk_that_no_longer_completes_it_is_removed_and_closed()
    {
        // The files had the right sizes, but the engine's check found pieces that do not match: it
        // will never finish, and seed-only it will never fetch them. It goes, files kept.
        var (attemptId, infoHash) = await ArrangeSeedingAsync();
        await WriteAsync(attemptId, MoviePath, MovieSize);
        _engine.Lose(infoHash);
        await SaveCheckpointsAsync();
        _engine.ScriptStream(infoHash, FakeTorrentEngine.Snapshot(infoHash, "downloading", progress: 0.6));

        await SaveCheckpointsAsync();

        Assert.Contains((infoHash, false), _engine.Removed);
        var task = await GetTaskAsync(attemptId);
        Assert.Equal(DownloadState.Removed, task!.State);
        Assert.Equal("SeedingLost", task.History[^1].Trigger);
    }

    [Fact]
    public async Task A_torrent_still_checking_its_files_is_given_the_time_to_finish()
    {
        var (attemptId, infoHash) = await ArrangeSeedingAsync();
        await WriteAsync(attemptId, MoviePath, MovieSize);
        _engine.Lose(infoHash);
        await SaveCheckpointsAsync();
        _engine.ScriptStream(infoHash, FakeTorrentEngine.Snapshot(infoHash, "checking_files", progress: 0.4));

        await SaveCheckpointsAsync();

        Assert.Empty(_engine.Removed);
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(attemptId))!.State);
    }

    // -- helpers ---------------------------------------------------------------------------------

    /// <summary>A download that finished and is seeding, with its layout known and a checkpoint taken.</summary>
    private async Task<(Guid AttemptId, string InfoHash)> ArrangeSeedingAsync(bool sampleSkipped = false)
    {
        var targetId = Uuid7.New();
        await using (var scope = _provider.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>();
            await commands.CreateIntentAsync(targetId, Uuid7.New(), "All");
            await commands.SelectCandidateAsync(Uuid7.New(), targetId, "g1", "magnet:?xt=urn:btih:g1");
        }

        await DrainAsync();
        var infoHash = _engine.NextInfoHash;
        _engine.SetFiles(
            infoHash,
            new TorrentFileInfo(0, MoviePath, MovieSize, FilePriorityLevel.Normal),
            new TorrentFileInfo(1, SamplePath, 512, sampleSkipped ? FilePriorityLevel.Skip : FilePriorityLevel.Normal));
        var seeding = FakeTorrentEngine.Snapshot(infoHash, "seeding", progress: 1.0, isFinished: true);
        _engine.ScriptStream(infoHash, seeding);
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().ApplyStatusAsync(infoHash, seeding);
        }

        await SaveCheckpointsAsync(); // the checkpoint a re-add resumes from

        var attemptId = (await AllTasksAsync()).Single().AttemptId;
        if (!sampleSkipped)
        {
            // On disk too, so only the file a test changes decides the outcome.
            await WriteAsync(attemptId, SamplePath, 512);
        }

        var task = await GetTaskAsync(attemptId);
        Assert.Equal(DownloadState.Seeding, task!.State);
        Assert.NotNull(task.ResumeData);
        return (attemptId, infoHash);
    }

    private async Task WriteAsync(Guid attemptId, string relativePath, int size)
    {
        var path = Path.Combine(_staging, attemptId.ToString(), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, new byte[size]);
    }

    private async Task SaveCheckpointsAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadService>().SaveCheckpointsAsync();
    }

    private async Task<DownloadTask?> GetTaskAsync(Guid attemptId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .FirstOrDefaultAsync(t => t.AttemptId == attemptId);
    }

    private async Task<List<DownloadTask>> AllTasksAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks.AsNoTracking().ToListAsync();
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 5; i++)
        {
            await using var scope = _provider.CreateAsyncScope();
            var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
            while (await relay.ProcessBatchAsync() > 0)
            {
            }

            var commands = scope.ServiceProvider.GetRequiredService<CommandProcessor>();
            while (await commands.ProcessBatchAsync() > 0)
            {
            }
        }
    }
}
