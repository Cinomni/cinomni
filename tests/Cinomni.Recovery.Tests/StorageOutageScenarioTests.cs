using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// A disk that fills up or goes away, and comes back. Writing pauses, what is already on the disks is not
/// touched, the wait has a reason a person can read, and everything goes on by itself afterwards — with
/// or without a restart in the middle, and without the goal ever counting it against the release.
/// </summary>
public sealed class StorageOutageScenarioTests : IAsyncLifetime
{
    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_storage");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task A_full_downloads_disk_pauses_the_transfer_across_a_restart_and_room_finishes_it()
    {
        // Arrange — half a transfer with a checkpoint, and a disk that fills up under it.
        var film = await _installation.WantFilmAsync("Full Disk");
        var release = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(release, "downloading");
        await _installation.PassAsync(TimeSpan.FromMinutes(1));
        _installation.Disks.Fill(StorageArea.Staging);

        // Act — it is paused, and a start does not hand it back to the engine: the disk is as full as before.
        await _installation.PassAsync(TimeSpan.FromMinutes(1));
        _installation.Fakes.Engine.ForgetEverything();
        await _installation.RestartAsync();
        await _installation.PassAsync(TimeSpan.FromMinutes(5), looks: 3);

        // Assert — the engine holds nothing, and the wait is there to read.
        Assert.False(_installation.Fakes.Engine.IsRunning(release.DownloadUrl));
        var held = await SummaryAsync(release);
        Assert.Equal(DownloadState.Paused, held.State);
        Assert.Equal(DownloadFailureCodes.StorageLow, held.HoldCode);
        Assert.NotNull(held.HeldSince);

        // Act — room again, with nobody touching anything.
        _installation.Disks.MakeRoom(StorageArea.Staging);
        await _installation.PassAsync(TimeSpan.FromMinutes(1));

        // Assert — from its checkpoint, and on to the library.
        Assert.True(_installation.Fakes.Engine.IsRunning(release.DownloadUrl));
        Assert.True(_installation.Fakes.Engine.Adds.Last().CarriedCheckpoint);
        await _installation.FinishAsync(release);
        await AssertMetByTheFirstAttemptAsync(film);
    }

    [Fact]
    public async Task A_full_library_disk_makes_the_import_wait_and_touches_nothing_that_is_already_there()
    {
        // Arrange — one film in the library, another one about to arrive.
        var kept = await _installation.WantFilmAsync("Already Here");
        await _installation.FinishAsync(await _installation.OfferAndChooseAsync(kept));
        var before = _installation.LibraryFiles;
        var film = await _installation.WantFilmAsync("Arriving Late");
        var release = await _installation.OfferAndChooseAsync(film);
        _installation.Disks.Fill(StorageArea.Library);

        // Act — a day of it, with a restart in the middle.
        await _installation.FinishAsync(release);
        await _installation.PassAsync(TimeSpan.FromHours(1), looks: 12);
        await _installation.RestartAsync();
        await _installation.PassAsync(TimeSpan.FromHours(1), looks: 12);

        // Assert — nothing written, moved or deleted, and the wait says why and until when.
        Assert.Equal(before, _installation.LibraryFiles);
        Assert.Empty(_installation.Fakes.FileSystem.Moved);
        // Only the places the import itself would have written to are cleaned; the film already there is not.
        Assert.DoesNotContain(_installation.Fakes.FileSystem.Deleted, path => !path.Contains("Arriving", StringComparison.Ordinal));
        Assert.Single(await _installation.AssetsOfAsync(kept));
        var waiting = await _installation.ImportOfAsync(release);
        Assert.Equal(ImportJobState.Pending, waiting.State);
        Assert.Equal(ImportReasons.StorageLow, waiting.ReasonCode);
        Assert.NotNull(waiting.WaitingSince);
        Assert.True(waiting.NextAttemptAt > _installation.Clock.Now);
        Assert.Equal(0, waiting.RecoveryAttempts);

        // One line about it, not one per look.
        Assert.Single(waiting.History, line => line.Note == "The library disk does not have enough free space.");
        Assert.Equal(IntentState.Importing, (await _installation.GoalAsync(film)).Intent.State);

        // Act and assert — room again.
        _installation.Disks.MakeRoom(StorageArea.Library);
        await _installation.PassAsync(TimeSpan.FromHours(1));
        await AssertMetByTheFirstAttemptAsync(film);
    }

    [Theory]
    [InlineData(StorageArea.Library, ImportReasons.LibraryUnavailable)]
    [InlineData(StorageArea.Staging, ImportReasons.StagingUnavailable)]
    public async Task A_disk_that_goes_away_and_comes_back_needs_no_restart(StorageArea area, string code)
    {
        var film = await _installation.WantFilmAsync($"Without {area}");
        var release = await _installation.OfferAndChooseAsync(film);
        _installation.Disks.Unmount(area);
        await _installation.FinishAsync(release);
        await _installation.PassAsync(TimeSpan.FromMinutes(1), looks: 30);

        // Half an hour of looking at the goal has not given up on it: somebody is waiting for the disk.
        Assert.Equal(code, (await _installation.ImportOfAsync(release)).ReasonCode);
        Assert.Equal(IntentState.Importing, (await _installation.GoalAsync(film)).Intent.State);
        Assert.Empty(_installation.LibraryFiles);

        _installation.Disks.Mount(area);
        await _installation.PassAsync(TimeSpan.FromMinutes(20), looks: 2);

        await AssertMetByTheFirstAttemptAsync(film);
    }

    [Fact]
    public async Task A_downloads_disk_that_is_away_never_turns_a_finished_download_into_a_lost_one()
    {
        var film = await _installation.WantFilmAsync("Finished Before");
        var release = await _installation.OfferAndChooseAsync(film);
        _installation.Disks.Unmount(StorageArea.Library); // so that the import is still to come
        await _installation.PassAsync(TimeSpan.FromMinutes(1)); // a checkpoint to seed from
        await _installation.FinishAsync(release);
        _installation.Disks.Unmount(StorageArea.Staging);

        // The engine restarted with the disk away and holds nothing, which is how a finished download was
        // once written off.
        _installation.Fakes.Engine.ForgetEverything();
        await _installation.RestartAsync();
        await _installation.PassAsync(TimeSpan.FromMinutes(10), looks: 6);

        var download = await _installation.DownloadOfAsync(release);
        Assert.Contains(download.State, new[] { DownloadState.Completed, DownloadState.Seeding });
        Assert.DoesNotContain(download.History, line => line.Trigger == "SeedingLost");

        _installation.Disks.Mount(StorageArea.Staging);
        _installation.Disks.Mount(StorageArea.Library);
        await _installation.PassAsync(TimeSpan.FromHours(1));
        await AssertMetByTheFirstAttemptAsync(film);
    }

    /// <summary>In the library once, by the release that was chosen first, with nothing held against it.</summary>
    private async Task AssertMetByTheFirstAttemptAsync(WantedFilm film)
    {
        var goal = await _installation.GoalAsync(film);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.Single(goal.Attempts);
        Assert.Null(goal.Intent.LastFailure);
        Assert.Empty(_installation.AttemptsFailed);
        var asset = Assert.Single(await _installation.AssetsOfAsync(film));
        Assert.Single(_installation.LibraryFiles, path => path.Contains(film.FileTitle, StringComparison.Ordinal));
        Assert.Single(_installation.Fakes.Events.MediaAvailable, media => media.AssetId == asset.Id);
    }

    private async Task<DownloadTaskSummary> SummaryAsync(OfferedRelease release)
    {
        var id = (await _installation.DownloadOfAsync(release)).Id;
        return await _installation.InScopeAsync(async services =>
            (await services.GetRequiredService<IDownloadQuery>().GetAsync(new DownloadTaskId(id)))!.Task);
    }
}
