using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Messaging;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// Downloads against a staging disk that fills up, goes away and comes back, over a real PostgreSQL: what
/// is in flight waits and goes on by itself, what has not started starts later, and the goal behind it
/// never hears of a failure. And the releases that really cannot start: whose fault each one was.
/// </summary>
public sealed class StorageHoldTests : IAsyncLifetime
{
    private readonly FakeTorrentEngine _engine = new();
    private readonly SwitchableStorageGuard _disk = new();
    private readonly MutableClock _clock = new();
    private readonly string _staging = Path.Combine(Path.GetTempPath(), "cinomni-storage-hold", Guid.NewGuid().ToString("N"));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_staging);
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_downloads_storage_hold",
            _engine,
            services =>
            {
                services.AddSingleton<IStorageGuard>(_disk);
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(new SidecarOptions { StagingPath = _staging });
            });
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        if (Directory.Exists(_staging))
        {
            Directory.Delete(_staging, recursive: true);
        }
    }

    [Fact]
    public async Task A_disk_that_fills_up_pauses_the_download_and_room_resumes_it_without_a_failure()
    {
        // Arrange
        var goal = await ArrangeDownloadAsync("g1");
        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "downloading", progress: 0.4));
        await SaveCheckpointsAsync();
        await DrainAsync();
        _disk.IsFull();

        // Act — two looks: the second finds everything as the disk wants it.
        await CheckStorageAsync();
        await CheckStorageAsync();

        // Assert — stopped here and at the engine, with the reason on it.
        var held = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Paused, held!.State);
        Assert.Single(held.History, line => line.Trigger == "StorageHold");
        Assert.Contains(_engine.NextInfoHash, _engine.Paused);
        var shown = await SummaryAsync(held.Id);
        Assert.True(shown.StorageHeld);
        Assert.Equal(DownloadFailureCodes.StorageLow, shown.HoldCode);
        Assert.NotNull(shown.HeldSince);

        // Act — room again.
        var addsBefore = _engine.Adds.Count;
        _disk.HasRoom();
        await CheckStorageAsync();
        await CheckStorageAsync();
        await DrainAsync();

        // Assert — handed back from its checkpoint, once, and its goal never moved.
        var resumed = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Downloading, resumed!.State);
        Assert.Null(resumed.StorageHoldSince);
        Assert.Equal(addsBefore + 1, _engine.Adds.Count);
        Assert.Equal(_engine.ResumeBlob, _engine.Adds.Last().ResumeData);
        var intent = await IntentAsync(goal.TargetId);
        Assert.Equal(IntentState.Downloading, intent.State);
        Assert.Null(intent.LastFailure);
    }

    [Fact]
    public async Task A_volume_that_cannot_be_read_does_not_release_what_a_full_disk_held()
    {
        var goal = await ArrangeDownloadAsync("g1");
        _disk.IsFull();
        await CheckStorageAsync();

        _disk.CannotTell();
        await CheckStorageAsync();

        Assert.Equal(DownloadState.Paused, (await GetTaskAsync(goal.AttemptId))!.State);
    }

    [Fact]
    public async Task A_download_a_person_paused_stays_paused_when_the_disk_recovers()
    {
        var goal = await ArrangeDownloadAsync("g1");
        var id = new DownloadTaskId((await GetTaskAsync(goal.AttemptId))!.Id);
        _disk.IsFull();
        await CheckStorageAsync();

        // Refused while the disk is full, and a pause on top of the hold is a decision of its own.
        await Assert.ThrowsAsync<StorageHoldException>(() => ControlAsync(service => service.ResumeAsync(id, force: true)));
        Assert.True(await ControlAsync(service => service.PauseAsync(id)));

        _disk.HasRoom();
        await CheckStorageAsync();

        var task = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Paused, task!.State);
        Assert.False(task.IsHeld);
        Assert.Empty(_engine.Resumed);

        Assert.True(await ControlAsync(service => service.ResumeAsync(id)));
        Assert.Equal(DownloadState.Downloading, (await GetTaskAsync(goal.AttemptId))!.State);
    }

    [Fact]
    public async Task Seeding_goes_on_while_the_disk_is_full()
    {
        var goal = await ArrangeDownloadAsync("g1");
        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "seeding", progress: 1, isFinished: true));
        _disk.IsFull();

        await CheckStorageAsync();

        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(goal.AttemptId))!.State);
        Assert.Empty(_engine.Paused);
    }

    [Fact]
    public async Task A_release_chosen_while_the_disk_is_full_waits_in_sight_and_starts_later()
    {
        // Arrange + Act — chosen with no room; nothing reaches the engine however often it is retried.
        _disk.IsFull();
        var goal = await ArrangeGoalAsync("g1");
        for (var minute = 0; minute < 12; minute++)
        {
            await DrainAsync();
            _clock.Now += TimeSpan.FromMinutes(1);
        }

        // Assert — waiting, not lost: Acquisition is told so and the operator sees why.
        Assert.Empty(_engine.Adds);
        var known = Assert.Single(await FindAsync(goal.AttemptId));
        Assert.Equal((AttemptDownloadStatus.Waiting, (Guid?)null), (known.Status, known.DownloadTaskId));
        var waiting = Assert.Single(await WaitingAsync());
        Assert.Equal(goal.IntentId, waiting.IntentId);
        Assert.Equal(DownloadFailureCodes.StorageLow, waiting.Why.Code);
        Assert.Equal(FailureClass.Environment, waiting.Why.Class);
        Assert.NotNull(waiting.NextTryAt);
        Assert.Equal(IntentState.Downloading, (await IntentAsync(goal.TargetId)).State);

        // Act — room.
        _disk.HasRoom();
        _clock.Now += TimeSpan.FromMinutes(2);
        await DrainAsync();

        // Assert — one download, and nothing left waiting.
        Assert.Single(_engine.Adds);
        Assert.Equal(DownloadState.Queued, (await GetTaskAsync(goal.AttemptId))!.State);
        Assert.Empty(await WaitingAsync());
        Assert.Null((await IntentAsync(goal.TargetId)).LastFailure);
    }

    [Fact]
    public async Task A_goal_given_up_while_its_release_waited_never_starts_it()
    {
        _disk.IsFull();
        var goal = await ArrangeGoalAsync("g1");
        await DrainAsync();

        await ControlAsync(async service =>
        {
            await service.RemoveForGoalAsync(goal.IntentId, deleteFiles: false);
            return true;
        });
        _disk.HasRoom();
        _clock.Now += TimeSpan.FromMinutes(2);
        await DrainAsync();

        Assert.Empty(_engine.Adds);
        Assert.Null(await GetTaskAsync(goal.AttemptId));
        Assert.Empty(await WaitingAsync());
    }

    /// <summary>
    /// The release is still in a command nobody has run: the worker is busy with something long. Calling the
    /// attempt off finds no transfer and nothing waiting, and the command must not start one afterwards.
    /// </summary>
    [Fact]
    public async Task An_attempt_called_off_before_its_release_arrives_never_starts()
    {
        var goal = await ArrangeGoalAsync("g1");
        for (var time = 0; time < 2; time++)
        {
            await ControlAsync(async service =>
            {
                await service.RemoveForGoalAsync(
                    goal.IntentId, deleteFiles: false, goal.AttemptId, inFlightOnly: true, lastAttemptId: goal.AttemptId);
                return true;
            });
        }

        await DrainAsync();

        Assert.Empty(_engine.Adds);
        Assert.Null(await GetTaskAsync(goal.AttemptId));
        Assert.Empty(await WaitingAsync());
    }

    [Fact]
    public async Task Calling_off_an_attempt_says_nothing_about_the_next_one()
    {
        var goal = await ArrangeGoalAsync("g1");
        await ControlAsync(async service =>
        {
            await service.RemoveForGoalAsync(
                goal.IntentId, deleteFiles: false, Guid.NewGuid(), inFlightOnly: true, lastAttemptId: Guid.NewGuid());
            return true;
        });

        await DrainAsync();

        Assert.Single(_engine.Adds);
    }

    [Fact]
    public async Task An_engine_that_runs_out_of_disk_first_is_held_and_not_failed()
    {
        var goal = await ArrangeDownloadAsync("g1");
        _disk.IsFull(); // the watch has not looked yet

        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(
            _engine.NextInfoHash, "downloading", progress: 0.4, error: "No space left on device"));
        await DrainAsync();

        var task = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Paused, task!.State);
        Assert.True(task.IsStorageHeld);
        Assert.Equal(IntentState.Downloading, (await IntentAsync(goal.TargetId)).State);
    }

    [Fact]
    public async Task An_engine_that_cannot_write_for_another_reason_fails_without_condemning_the_release()
    {
        var goal = await ArrangeDownloadAsync("g1");

        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(
            _engine.NextInfoHash, "downloading", progress: 0.4, error: "Permission denied"));
        await DrainAsync();

        var task = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Error, task!.State);
        Assert.Equal(DownloadFailureCodes.StorageError, task.LastFailureCode);
        var failure = (await IntentAsync(goal.TargetId)).LastFailure;
        Assert.Equal((FailureClass.Environment, DownloadFailureCodes.StorageError), (failure!.Class, failure.Code));
    }

    [Fact]
    public async Task A_missing_staging_folder_never_makes_a_finished_download_lost()
    {
        // Arrange — seeding and checkpointed; then the mount goes away and the engine, restarted, has
        // nothing. The guard has not noticed yet: the empty folder is what gives it away.
        _engine.PinInfoHash = true;
        var goal = await ArrangeDownloadAsync("g1");
        _engine.SetFiles(_engine.NextInfoHash, new TorrentFileInfo(0, "Film/Film.mkv", 4, FilePriorityLevel.Normal));
        var seeding = FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "seeding", progress: 1, isFinished: true);
        _engine.ScriptStream(_engine.NextInfoHash, seeding);
        await ApplyStatusAsync(seeding);
        await SaveCheckpointsAsync();
        _engine.Lose(_engine.NextInfoHash);

        // Act + Assert — an empty mount point, then no folder at all, then a guard that knows.
        await SaveCheckpointsAsync();
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(goal.AttemptId))!.State);

        Directory.Delete(_staging);
        await SaveCheckpointsAsync();
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(goal.AttemptId))!.State);

        Directory.CreateDirectory(Path.Combine(_staging, "lost+found"));
        _disk.IsMissing();
        await SaveCheckpointsAsync();
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(goal.AttemptId))!.State);

        // An engine that still has it, and finds its files gone, says nothing either while they are away.
        _engine.ScriptStream(_engine.NextInfoHash, FakeTorrentEngine.Snapshot(
            _engine.NextInfoHash, "seeding", progress: 1, isFinished: true, error: "No such file or directory"));
        await SaveCheckpointsAsync();
        Assert.Equal(DownloadState.Seeding, (await GetTaskAsync(goal.AttemptId))!.State);
        Assert.Empty(_engine.Removed);

        // Back, with its file where it was: it seeds again.
        _engine.Lose(_engine.NextInfoHash);
        _disk.HasRoom();
        var file = Path.Combine(_staging, goal.AttemptId.ToString(), "Film", "Film.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, new byte[4]);
        await SaveCheckpointsAsync();

        var task = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Seeding, task!.State);
        Assert.Equal("SeedingResumed", task.History[^1].Trigger);
    }

    [Fact]
    public async Task Recovery_does_not_hand_a_download_back_into_a_folder_that_is_not_there()
    {
        var goal = await ArrangeDownloadAsync("g1");
        await SaveCheckpointsAsync();
        var adds = _engine.Adds.Count;
        _disk.IsMissing();

        Assert.False(await ControlAsync(async service => await service.RecoverAsync() > 0));
        await CheckStorageAsync(); // the watch's first look holds what recovery left alone
        Assert.Equal(adds, _engine.Adds.Count);
        Assert.Equal(DownloadFailureCodes.StorageUnavailable, (await SummaryAsync((await GetTaskAsync(goal.AttemptId))!.Id)).HoldCode);

        // A restart while it is held leaves it to the watch.
        _disk.HasRoom();
        Assert.False(await ControlAsync(async service => await service.RecoverAsync() > 0));
        await CheckStorageAsync();

        Assert.Equal(adds + 1, _engine.Adds.Count);
        Assert.Equal(DownloadState.Downloading, (await GetTaskAsync(goal.AttemptId))!.State);
    }

    [Fact]
    public async Task A_magnet_nobody_describes_fails_after_its_own_shorter_limit()
    {
        _engine.NextName = string.Empty;
        var goal = await ArrangeDownloadAsync("g1");
        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "downloading_metadata", name: ""));

        _clock.Now += TimeSpan.FromMinutes(30);
        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "downloading_metadata", name: ""));

        // Said beforehand: since when nothing moves, and when it is given up.
        var task = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.ResolvingMetadata, task!.State);
        var shown = await SummaryAsync(task.Id);
        Assert.NotNull(shown.StalledSince);
        Assert.Equal(shown.StalledSince!.Value + new TransferOptions().MetadataTimeout, shown.GivesUpAt);

        _clock.Now += TimeSpan.FromMinutes(100);
        await ApplyStatusAsync(FakeTorrentEngine.Snapshot(_engine.NextInfoHash, "downloading_metadata", name: ""));
        await DrainAsync();

        var failed = await GetTaskAsync(goal.AttemptId);
        Assert.Equal(DownloadState.Error, failed!.State);
        Assert.Equal(DownloadFailureCodes.MetadataTimeout, failed.LastFailureCode);
        var known = Assert.Single(await FindAsync(goal.AttemptId));
        Assert.Equal((AttemptDownloadStatus.Failed, FailureClass.Release), (known.Status, known.Failure!.Class));
        Assert.Equal(IntentState.Searching, (await IntentAsync(goal.TargetId)).State);
    }

    [Theory]
    [InlineData(StatusCode.Unavailable, FailureClass.Environment, DownloadFailureCodes.EngineUnavailable)]
    [InlineData(StatusCode.Unknown, FailureClass.Release, DownloadFailureCodes.LinkUnusable)]
    public async Task A_release_that_never_started_says_whose_fault_it_was(
        StatusCode status, FailureClass expectedClass, string expectedCode)
    {
        _engine.AddFailure = new RpcException(new Status(status, "Exception calling application: invalid bencoding"));
        var goal = await ArrangeGoalAsync("g1");
        await DrainAsync();

        // While it is being retried it is seen to wait, with the reason of the last try.
        Assert.Equal(expectedCode, Assert.Single(await WaitingAsync()).Why.Code);
        Assert.Equal(AttemptDownloadStatus.Waiting, Assert.Single(await FindAsync(goal.AttemptId)).Status);

        // Twelve tries with waits of up to half an hour: a command that waits on the engine is patient.
        for (var round = 0; round < 30; round++)
        {
            _clock.Now += TimeSpan.FromMinutes(6);
            await DrainAsync();
        }

        var intent = await IntentAsync(goal.TargetId);
        Assert.Equal(IntentState.Searching, intent.State);
        Assert.Equal((expectedClass, expectedCode), (intent.LastFailure!.Class, intent.LastFailure.Code));
        Assert.Empty(await WaitingAsync());
    }

    [Fact]
    public async Task A_removed_download_is_a_persons_doing_and_not_the_releases()
    {
        var goal = await ArrangeDownloadAsync("g1");
        var id = new DownloadTaskId((await GetTaskAsync(goal.AttemptId))!.Id);

        await ControlAsync(service => service.RemoveAsync(id, deleteFiles: false));
        await DrainAsync();

        var failure = (await IntentAsync(goal.TargetId)).LastFailure;
        Assert.Equal((FailureClass.Manual, DownloadFailureCodes.Removed), (failure!.Class, failure.Code));
    }

    // -- helpers ---------------------------------------------------------------------------------

    private sealed record Goal(Guid TargetId, Guid IntentId, Guid AttemptId);

    private async Task<Goal> ArrangeDownloadAsync(string releaseGuid)
    {
        var goal = await ArrangeGoalAsync(releaseGuid);
        await DrainAsync();
        return goal;
    }

    private async Task<Goal> ArrangeGoalAsync(string releaseGuid)
    {
        var targetId = Uuid7.New();
        await using var scope = _provider.CreateAsyncScope();
        var commands = scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>();
        await commands.CreateIntentAsync(targetId, Uuid7.New(), "All");
        await commands.SelectCandidateAsync(Uuid7.New(), targetId, releaseGuid, $"magnet:?xt=urn:btih:{releaseGuid}");
        var query = scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>();
        var intent = await query.GetByTargetAsync(targetId);
        var detail = await query.GetAsync(intent!.Id.Value);
        return new Goal(targetId, intent.Id.Value, detail!.Attempts.Single().Id.Value);
    }

    private async Task ApplyStatusAsync(TorrentSnapshot snapshot)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadService>().ApplyStatusAsync(snapshot.InfoHash, snapshot);
    }

    private async Task CheckStorageAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<StorageWatchService>().CheckAsync();
    }

    private async Task SaveCheckpointsAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DownloadService>().SaveCheckpointsAsync();
    }

    private async Task<bool> ControlAsync(Func<DownloadService, Task<bool>> action)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<DownloadService>());
    }

    private async Task<DownloadTask?> GetTaskAsync(Guid attemptId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var task = await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .FirstOrDefaultAsync(t => t.AttemptId == attemptId);
        task?.History.Sort((left, right) => left.Seq.CompareTo(right.Seq));
        return task;
    }

    private async Task<DownloadTaskSummary> SummaryAsync(Guid taskId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var active = await scope.ServiceProvider.GetRequiredService<IDownloadQuery>().ListActiveAsync();
        return Assert.Single(active, task => task.Id.Value == taskId);
    }

    private async Task<IReadOnlyList<AttemptDownload>> FindAsync(Guid attemptId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDownloadQuery>().FindByAttemptsAsync([attemptId]);
    }

    private async Task<IReadOnlyList<WaitingDownloadSummary>> WaitingAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDownloadQuery>().ListWaitingAsync();
    }

    private async Task<AcquisitionIntentSummary> IntentAsync(Guid targetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>().GetByTargetAsync(targetId))!;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            int commands;
            int events;
            await using (var scope = _provider.CreateAsyncScope())
            {
                commands = await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync();
            }

            await using (var scope = _provider.CreateAsyncScope())
            {
                events = await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync();
            }

            if (commands == 0 && events == 0)
            {
                break;
            }
        }
    }
}
