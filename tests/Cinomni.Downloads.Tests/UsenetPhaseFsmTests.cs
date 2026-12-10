using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Cinomni.Downloads.Usenet;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The steps of a Usenet download after its articles: legal moves are taken and written on the history,
/// anything else changes nothing, so a step run again after a restart cannot move a task twice.
/// </summary>
public sealed class UsenetPhaseFsmTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-10T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void A_download_goes_through_verify_repair_and_unpack_writing_each_step_down()
    {
        var task = Downloading();

        Assert.True(task.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", "Every article arrived.", Now));
        Assert.True(task.EnterUsenetPhase(UsenetPhase.Repairing, "Repair", "1 file is damaged.", Now));
        Assert.True(task.EnterUsenetPhase(UsenetPhase.Unpacking, "Repaired", "par2 rebuilt 4 blocks.", Now));

        Assert.Equal(UsenetPhase.Unpacking, task.UsenetPhase);
        Assert.Equal(DownloadState.Downloading, task.State);
        Assert.Equal(["Verify", "Repair", "Repaired"], task.History.Skip(2).Select(h => h.Trigger));
        Assert.Equal("par2 rebuilt 4 blocks.", task.History[^1].Note);
    }

    [Fact]
    public void A_verification_short_of_blocks_goes_back_to_fetching_and_returns()
    {
        var task = Downloading();
        task.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now);

        Assert.True(task.EnterUsenetPhase(UsenetPhase.Fetching, "FetchRecovery", "par2 needs 4 more blocks.", Now));
        Assert.True(task.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now));
    }

    [Fact]
    public void A_release_with_nothing_to_verify_goes_straight_to_unpacking()
    {
        var task = Downloading();

        Assert.True(task.EnterUsenetPhase(UsenetPhase.Unpacking, "Unpack", null, Now));
    }

    [Theory]
    [InlineData(UsenetPhase.Repairing)]
    [InlineData(UsenetPhase.Fetching)]
    public void A_step_cannot_be_skipped_or_taken_out_of_order_from_fetching(UsenetPhase phase)
    {
        var task = Downloading();
        var before = task.History.Count;

        Assert.False(task.EnterUsenetPhase(phase, "x", null, Now));
        Assert.Equal(before, task.History.Count);
        Assert.Null(task.UsenetPhase);
    }

    [Fact]
    public void Unpacking_is_the_last_step_and_repeating_one_changes_nothing()
    {
        var task = Downloading();
        task.EnterUsenetPhase(UsenetPhase.Unpacking, "Unpack", null, Now);
        var before = task.History.Count;

        Assert.False(task.EnterUsenetPhase(UsenetPhase.Unpacking, "Unpack", null, Now));
        Assert.False(task.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now));
        Assert.False(task.EnterUsenetPhase(UsenetPhase.Repairing, "Repair", null, Now));
        Assert.Equal(before, task.History.Count);
    }

    [Fact]
    public void A_torrent_or_a_download_that_is_not_running_has_no_usenet_step()
    {
        var torrent = DownloadTask.Create(Uuid7.New(), Uuid7.New(), Uuid7.New(), Uuid7.New(), "g", "magnet:?xt=urn:btih:abc", "/s", SeedingPolicy.Unbounded, Now);
        torrent.MarkDownloading(Now);
        var queued = DownloadTask.Create(Uuid7.New(), Uuid7.New(), Uuid7.New(), Uuid7.New(), "g", "https://i/nzb", "/s", SeedingPolicy.Unbounded, Now, protocol: DownloadProtocols.Usenet);
        var failed = Downloading();
        failed.Fail("gone", Now);

        Assert.False(torrent.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now));
        Assert.False(queued.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now));
        Assert.False(failed.EnterUsenetPhase(UsenetPhase.Verifying, "Verify", null, Now));
    }

    [Fact]
    public void A_finished_step_is_written_down_without_moving_the_task()
    {
        var task = Downloading();
        task.EnterUsenetPhase(UsenetPhase.Unpacking, "Unpack", null, Now);

        task.RecordUsenetStep("Unpacked", "Unpacked 1 video file (4 GB) from 1 archive.", Now);

        Assert.Equal(DownloadState.Downloading, task.History[^1].ToState);
        Assert.Equal("Unpacked", task.History[^1].Trigger);
        Assert.Equal(UsenetPhase.Unpacking, task.UsenetPhase);
    }

    private static DownloadTask Downloading()
    {
        var task = DownloadTask.Create(Uuid7.New(), Uuid7.New(), Uuid7.New(), Uuid7.New(), "g", "https://i/nzb", "/s", SeedingPolicy.Unbounded, Now, protocol: DownloadProtocols.Usenet);
        task.MarkDownloading(Now);
        return task;
    }
}
