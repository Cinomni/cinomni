using Cinomni.Acquisition.Contracts;
using Cinomni.Import.Contracts;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// The process dies in the one gap no transaction can close: the film's file is already in the library
/// and nothing says so yet. The next start finds its own file there and finishes the job, instead of
/// putting a second copy beside it or setting the first one aside.
/// </summary>
public sealed class LandedNotCommittedScenarioTests : IAsyncLifetime
{
    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_landed");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task A_file_that_landed_before_the_process_died_is_registered_once_and_in_place()
    {
        var film = await _installation.WantFilmAsync("Half Written Down");
        var release = await _installation.OfferAndChooseAsync(film);
        _installation.Fakes.FileSystem.DieAfterNextLink = true;
        await _installation.FinishAsync(release);

        // The file is there; the job knows nothing of it and nobody was told.
        var landed = Assert.Single(_installation.LibraryFiles);
        Assert.Equal(ImportJobState.Pending, (await _installation.ImportOfAsync(release)).State);
        Assert.Empty(await _installation.AssetsOfAsync(film));

        await _installation.RestartAsync();

        Assert.Equal([landed], _installation.LibraryFiles);
        Assert.Empty(_installation.Fakes.FileSystem.Moved);
        var asset = Assert.Single(await _installation.AssetsOfAsync(film));
        Assert.Equal(asset.Id, Assert.Single(_installation.Fakes.Events.MediaAvailable).AssetId);
        Assert.Single(_installation.Fakes.Events.ImportCompleted);
        Assert.Equal(IntentState.Available, (await _installation.GoalAsync(film)).Intent.State);
    }
}
