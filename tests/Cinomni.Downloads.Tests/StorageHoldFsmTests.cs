using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Cinomni.Downloads.Usenet;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Storage;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The storage hold as pure state-machine rules, alone and together with the network hold and a
/// person's own pause: a download starts again only when the last thing that stopped it is gone, and
/// never when that last thing was a person.
/// </summary>
public sealed class StorageHoldFsmTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Now.AddMinutes(5);

    private static DownloadTask Downloading(string protocol = DownloadProtocols.Torrent)
    {
        var task = DownloadTask.Create(
            intentId: Guid.NewGuid(),
            attemptId: Guid.NewGuid(),
            workId: Guid.NewGuid(),
            targetId: Guid.NewGuid(),
            releaseGuid: "release-1",
            downloadUrl: "magnet:?xt=urn:btih:abc",
            savePath: "/data/staging",
            policy: SeedingPolicy.Unbounded,
            now: Now,
            protocol: protocol);
        task.MarkDownloading(Now);
        return task;
    }

    [Theory]
    [InlineData(DownloadProtocols.Torrent)]
    [InlineData(DownloadProtocols.Usenet)]
    public void A_full_disk_pauses_a_download_and_room_starts_it_again(string protocol)
    {
        var task = Downloading(protocol);

        Assert.True(task.HoldForStorage(StorageReasons.BelowFloor, Now));

        Assert.Equal(DownloadState.Paused, task.State);
        Assert.Equal(StorageReasons.BelowFloor, task.StorageHoldReason);
        Assert.Equal("StorageHold", task.History[^1].Trigger);
        Assert.Null(task.LastError); // a hold is not a failure
        Assert.False(task.HoldForStorage(StorageReasons.BelowFloor, Later)); // once

        Assert.True(task.ReleaseStorageHold(Later));

        Assert.Equal(DownloadState.Downloading, task.State);
        Assert.Null(task.StorageHoldSince);
        Assert.Equal("StorageRelease", task.History[^1].Trigger);
        Assert.False(task.ReleaseStorageHold(Later));
    }

    [Fact]
    public void A_download_paused_by_hand_before_the_disk_filled_stays_paused()
    {
        var task = Downloading();
        task.Pause(Now);

        Assert.True(task.HoldForStorage(StorageReasons.BelowFloor, Now));
        Assert.True(task.ReleaseStorageHold(Later));

        Assert.Equal(DownloadState.Paused, task.State);
        Assert.False(task.IsHeld);
    }

    [Fact]
    public void A_download_paused_by_hand_while_it_was_held_stays_paused()
    {
        var task = Downloading();
        task.HoldForStorage(StorageReasons.BelowFloor, Now);

        task.Pause(Now);
        task.Pause(Now); // written down once
        task.ReleaseStorageHold(Later);

        Assert.Equal(DownloadState.Paused, task.State);
        Assert.Single(task.History, line => line.Trigger == "Pause");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_holds_let_go_only_when_both_are_over(bool networkFirst)
    {
        var task = Downloading();
        task.HoldForNetwork("tunnel-device-missing", Now);
        task.HoldForStorage(StorageReasons.BelowFloor, Now);

        if (networkFirst)
        {
            task.ReleaseNetworkHold(Later);
        }
        else
        {
            task.ReleaseStorageHold(Later);
        }

        Assert.Equal(DownloadState.Paused, task.State);
        Assert.True(task.IsHeld);

        if (networkFirst)
        {
            task.ReleaseStorageHold(Later);
        }
        else
        {
            task.ReleaseNetworkHold(Later);
        }

        Assert.Equal(DownloadState.Downloading, task.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_held_download_refuses_to_resume_even_when_forced(bool force)
    {
        var task = Downloading();
        task.HoldForStorage(StorageReasons.Missing, Now);

        var refusal = Assert.Throws<StorageHoldException>(() => task.Resume(Later, force));

        Assert.Equal(StorageReasons.Missing, refusal.Reason);
        Assert.Equal(DownloadState.Paused, task.State);
    }

    [Fact]
    public void A_finished_or_seeding_download_is_never_held()
    {
        var task = Downloading();
        task.MarkCompleted("/data/staging/Film", Now);
        Assert.False(task.HoldForStorage(StorageReasons.BelowFloor, Now));

        task.MarkSeeding(Now);
        Assert.False(task.HoldForStorage(StorageReasons.BelowFloor, Now));
        Assert.Equal(DownloadState.Seeding, task.State);
    }

    [Fact]
    public void A_held_download_does_not_stall_and_starts_its_clock_afresh()
    {
        var task = Downloading();
        task.TrackProgress(0, engineWaiting: false, Now);
        task.HoldForStorage(StorageReasons.BelowFloor, Now);

        var muchLater = Now.AddDays(3);
        Assert.Null(task.StillSince);
        Assert.False(task.HasStalled(TimeSpan.FromHours(24), muchLater));

        task.ReleaseStorageHold(muchLater);
        Assert.Equal(muchLater, task.StillSince);
    }

    [Fact]
    public void A_download_that_stops_reports_no_speed()
    {
        var finished = Downloading();
        finished.UpdateProgress(0.99, 5_000_000, 90_000, 12, 4, 0, 0, 0, Now);
        finished.UpdateProgress(1, 5_000_000, 90_000, 12, 4, 0, 0, 0, Now); // the engine's last sample
        finished.MarkCompleted("/data/staging/Film", Now);
        Assert.Equal(0, finished.DownloadRate);

        // Seeding goes on uploading, and a later sample must not bring a download speed back.
        finished.MarkSeeding(Now);
        finished.UpdateProgress(1, 7, 90_000, 12, 4, 0, 0, 0, Now);
        Assert.Equal((0, 90_000), (finished.DownloadRate, finished.UploadRate));
        finished.Remove(Now);
        Assert.Equal((0, 0), (finished.DownloadRate, finished.UploadRate));

        var paused = Downloading();
        paused.UpdateProgress(0.5, 5_000_000, 90_000, 12, 4, 0, 0, 0, Now);
        paused.Pause(Now);
        Assert.Equal((0, 0), (paused.DownloadRate, paused.UploadRate));

        var failed = Downloading();
        failed.UpdateProgress(0.5, 5_000_000, 90_000, 12, 4, 0, 0, 0, Now);
        failed.Fail("gone", Now);
        Assert.Equal((0, 0), (failed.DownloadRate, failed.UploadRate));
    }

    [Fact]
    public void A_magnet_that_has_not_said_what_it_is_gets_the_shorter_limit()
    {
        var stall = TimeSpan.FromHours(24);
        var metadata = TimeSpan.FromHours(2);
        var task = DownloadTask.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "r", "magnet:?xt=urn:btih:abc",
            "/data/staging", SeedingPolicy.Unbounded, Now);
        task.MarkResolvingMetadata(Now);
        task.TrackProgress(0, engineWaiting: false, Now);

        Assert.True(task.AwaitsMetadata);
        Assert.Equal(metadata, task.PatienceFor(stall, metadata));
        // A stall limit set shorter than the metadata one still wins: the limits only ever shorten.
        Assert.Equal(TimeSpan.FromHours(1), task.PatienceFor(TimeSpan.FromHours(1), metadata));

        // Once it knows, the time spent finding out is not held against the transfer.
        task.OnAdded("hash", "Film", Now.AddHours(1));
        task.MarkDownloading(Now.AddHours(1));
        Assert.False(task.AwaitsMetadata);
        Assert.Equal(stall, task.PatienceFor(stall, metadata));
        Assert.Equal(Now.AddHours(1), task.StillSince);
    }

    [Fact]
    public void A_failure_keeps_its_class_and_an_old_one_reads_as_the_releases()
    {
        var task = Downloading();
        Assert.Null(task.LastFailure);

        task.Fail("disk", Now, FailureClass.Environment, DownloadFailureCodes.StorageError);

        Assert.Equal(new Failure("disk", FailureClass.Environment, DownloadFailureCodes.StorageError), task.LastFailure);
        Assert.False(task.Fail("again", Now, FailureClass.Release));
        Assert.Equal(FailureClass.Environment, task.LastFailure!.Class);
    }
}
