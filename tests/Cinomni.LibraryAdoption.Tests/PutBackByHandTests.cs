using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// What somebody does with the files of the library changes whose place it is: an imported file that was set
/// aside and put back is theirs from then on, and a place they have emptied is free again.
/// </summary>
public sealed class PutBackByHandTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string BestRelease = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";
    private const string Best = $"{BestRelease}/{BestRelease}.mkv";
    private const string Episode = "Northern Line (2010)/Season 01/Northern Line - S01E01 - Part 1.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_put_back");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    // -- out of the recycle folder ----------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_file_put_back_from_the_recycle_folder_is_not_set_aside_again(bool isScannedBefore, bool isScannedAfter)
    {
        await PutBackAsync(isScannedBefore, isScannedAfter);

        await ImportAsync(BestRelease, height: 2160);

        Assert.Equal(Best, await _lab.PlayedForAsync(_film));
        Assert.True(IsThere(Old), "Somebody put it back, and it was taken away again.");
        Assert.False(IsThere(New));
        Assert.EndsWith($"-{NewRelease}.mkv", Assert.Single(_lab.SetAside()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_file_put_back_from_the_recycle_folder_does_not_go_with_its_title(bool isScannedBefore, bool isScannedAfter)
    {
        await PutBackAsync(isScannedBefore, isScannedAfter);

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.True(IsThere(Old));
        Assert.False(IsThere(New));
        await AssertTheDeletionIsDoneAsync();
    }

    [Fact]
    public async Task Imports_an_earlier_version_wrote_down_are_judged_by_when_their_job_began()
    {
        await PutBackAsync(isScannedBefore: true, isScannedAfter: false);
        await ImportAsync($"again/{NewRelease}", height: 2160);
        await _lab.WithAsync<ImportDbContext>(database => database.Database.ExecuteSqlRawAsync(
            "UPDATE import.import_file_matches SET landed_at = NULL"));

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.True(IsThere(Old));
        Assert.False(IsThere(New));
        await AssertTheDeletionIsDoneAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_older_file_put_back_over_an_upgrade_of_the_same_name_is_the_households(bool isScanned)
    {
        await ImportAsync(OldRelease, height: 720);
        await ScanAsync();
        await ImportAsync($"again/{OldRelease}", height: 1080);
        var older = await RestoreAsync(Old);
        await ScanIfAsync(isScanned);

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.Equal(older, await File.ReadAllTextAsync(_lab.Managed.PathOf(Old)));
        await AssertTheDeletionIsDoneAsync();
    }

    [Fact]
    public async Task A_name_that_is_used_again_after_its_file_was_set_aside_is_an_imports()
    {
        await ImportAsync(OldRelease, height: 720);
        await ImportAsync(NewRelease);
        await ImportAsync($"again/{OldRelease}", height: 2160);
        Assert.Equal(Old, await _lab.PlayedForAsync(_film));

        await ImportAsync(BestRelease, height: 2160);
        Assert.Equal(Best, await _lab.PlayedForAsync(_film));
        Assert.False(IsThere(Old));
        Assert.Equal(3, _lab.SetAside().Count);

        await ImportAsync($"once more/{OldRelease}", height: 2160);
        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.False(IsThere(Old));
    }

    // -- a place somebody emptied -----------------------------------------------------------------

    [Fact]
    public async Task A_film_lands_under_its_own_name_again_and_again_after_the_households_file_is_gone()
    {
        await ImportAsync(NewRelease);
        for (var round = 1; round <= 3; round++)
        {
            await ReplaceAndDeleteAsync(New);

            await ImportAsync($"round {round}/{NewRelease}", height: 1080 + round);

            Assert.Equal(New, await _lab.PlayedForAsync(_film));
        }

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.False(IsThere(New));
        await AssertTheDeletionIsDoneAsync();
    }

    [Fact]
    public async Task An_episode_lands_in_the_folder_of_its_series_again_and_again_after_the_households_file_is_gone()
    {
        var show = await _lab.AddShowAsync("Northern Line", 2010, "201");
        var episode = (await _lab.EpisodesAsync(show))[0].Id;
        await _lab.FinishEpisodesAsync(show, [episode], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");
        for (var round = 1; round <= 3; round++)
        {
            await ReplaceAndDeleteAsync(Episode);

            await _lab.FinishEpisodesAsync(show, [episode], $"Northern.Line.S01E01.1080p.BluRay.x264-R{round}.mkv");

            Assert.Equal(Episode, await _lab.PlayedForAsync(episode));
            await _lab.AssertCatalogueAgreesWithLibraryAsync();
        }
    }

    [Fact]
    public async Task What_lands_in_a_place_the_household_had_is_replaced_like_any_other_import()
    {
        await ImportAsync(NewRelease);
        await ReplaceAndDeleteAsync(New);
        await ImportAsync($"again/{NewRelease}");

        await ImportAsync($"and again/{NewRelease}", height: 2160);

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.Single(_lab.SetAside());
    }

    [Fact]
    public async Task The_place_of_a_file_of_the_household_that_is_still_there_is_not_free()
    {
        await ImportAsync(NewRelease);
        await ScanAsync();
        _lab.Managed.ReplaceByHand(New);
        await ScanAsync();

        await ImportAsync($"again/{NewRelease}", height: 2160);

        Assert.NotEqual(New, await _lab.PlayedForAsync(_film));
        Assert.Contains("the household's own copy", await File.ReadAllTextAsync(_lab.Managed.PathOf(New)), StringComparison.Ordinal);
    }

    // -- helpers ----------------------------------------------------------------------------------

    private bool IsThere(string relativePath) => File.Exists(_lab.Managed.PathOf(relativePath));

    private async Task ImportAsync(string release, int height = 1080)
    {
        await _lab.FinishDownloadAsync(_film, $"{release}.mkv", height);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    /// <summary>A better film came under another name, and somebody takes the old one out of the recycle folder.</summary>
    private async Task PutBackAsync(bool isScannedBefore, bool isScannedAfter)
    {
        await ImportAsync(OldRelease, height: 720);
        await ScanIfAsync(isScannedBefore);
        await ImportAsync(NewRelease);
        Assert.False(IsThere(Old));
        await RestoreAsync(Old);
        await ScanIfAsync(isScannedAfter);
        Assert.Equal(New, await _lab.PlayedForAsync(_film));
    }

    private async Task<string> RestoreAsync(string relativePath)
    {
        var recycled = Assert.Single(_lab.SetAside());
        File.Move(recycled, _lab.Managed.PathOf(relativePath), overwrite: true);
        return await File.ReadAllTextAsync(_lab.Managed.PathOf(relativePath));
    }

    /// <summary>The household puts its own file in the place, a scan sees it, and then it is deleted by hand.</summary>
    private async Task ReplaceAndDeleteAsync(string relativePath)
    {
        await ScanAsync();
        _lab.Managed.ReplaceByHand(relativePath);
        await ScanAsync();
        Assert.Equal(LibraryFileOrigin.Adopted, (await _lab.FileAsync(relativePath)).Origin);
        _lab.Managed.Delete(relativePath);
        await ScanAsync();
        Assert.Equal(LibraryFileState.Missing, (await _lab.FileAsync(relativePath)).State);
    }

    private Task ScanIfAsync(bool condition) => condition ? ScanAsync() : Task.CompletedTask;

    private async Task ScanAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(_managed)).State);
    }

    private async Task AssertTheDeletionIsDoneAsync() =>
        Assert.Equal(CommandState.Completed, (await _lab.WithAsync<OperationsDbContext, QueuedCommand>(database =>
            database.Commands.AsNoTracking().SingleAsync(command => command.CommandType == "import.delete-work-files"))).State);
}
