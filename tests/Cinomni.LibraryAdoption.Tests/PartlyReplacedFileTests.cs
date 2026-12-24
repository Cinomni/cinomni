using Cinomni.Acquisition.Persistence;
using Cinomni.Catalog.Application;
using Cinomni.Catalog.Persistence;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// One file can hold two episodes, and a better one arrive for only one of them. The library then plays the
/// better one and lets go of the file; what the catalogue says of the other episode has to follow.
/// </summary>
public sealed class PartlyReplacedFileTests : IAsyncLifetime
{
    private const string Both = "Harbour Watch/Season 01/Harbour Watch S01E01-E02.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _watch;
    private Guid[] _parts = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_partly_replaced");
        _lab.Shows.Add("202", "Harbour Watch", 2014, seasons: [2]);
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _watch = await _lab.AddShowAsync("Harbour Watch", 2014, "202");
        _parts = [.. (await _lab.EpisodesAsync(_watch)).Select(episode => episode.Id)];
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task The_other_episode_of_an_imported_file_is_not_available_any_more_and_not_searched_for()
    {
        await _lab.FinishEpisodesAsync(_watch, _parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.MonitorAsync(_watch);
        await _lab.SweepAsync();
        var goals = await GoalsAsync();

        await _lab.FinishEpisodesAsync(_watch, [_parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");

        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        Assert.Null(await _lab.PlayedForAsync(_parts[1]));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        // Like any other file that is not there any more, it is for a person to ask for.
        await _lab.SweepAsync();
        await _lab.AssertNothingWasDownloadedAsync(goals);
    }

    [Fact]
    public async Task A_season_that_brings_both_leaves_both_available()
    {
        await _lab.FinishEpisodesAsync(_watch, _parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");

        await _lab.FinishEpisodesAsync(
            _watch, _parts, "Harbour.Watch.S01.1080p.BluRay.x264-GRP", "Harbour.Watch.S01E01.1080p.mkv", "Harbour.Watch.S01E02.1080p.mkv");

        Assert.All(await _lab.EpisodesAsync(_watch), episode => Assert.True(episode.HasAsset));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_other_episode_can_be_had_from_the_file_again_without_losing_the_better_one(int scans)
    {
        const string Imported = "Harbour Watch (2014)/Season 01/Harbour Watch - S01E01-E02 - Part 1.mkv";
        const string Better = "Harbour Watch (2014)/Season 01/Harbour Watch - S01E01 - Part 1.mkv";
        await _lab.FinishEpisodesAsync(_watch, _parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");
        await ScanAsync(_managed);
        await _lab.FinishEpisodesAsync(_watch, [_parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");
        for (var scan = 0; scan < scans; scan++)
        {
            await ScanAsync(_managed);
        }

        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, Provider: "tvdb", ExternalId: "202", Season: 1, Episodes: [2]), adopt: true),
            Imported);

        Assert.Equal((Better, Imported), (await _lab.PlayedForAsync(_parts[0]), await _lab.PlayedForAsync(_parts[1])));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        await _lab.FinishEpisodesAsync(_watch, [_parts[1]], "Harbour.Watch.S01E02.1080p.BluRay.x264-GRP.mkv");
        await ScanAsync(_managed);
        await ScanAsync(_managed);
        Assert.Equal(Better, await _lab.PlayedForAsync(_parts[0]));
        Assert.All(await _lab.EpisodesAsync(_watch), episode => Assert.True(episode.HasAsset));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_other_episode_of_an_adopted_file_is_neither_available_nor_waited_for(bool isMissing)
    {
        var folder = await AdoptBothAsync();
        if (isMissing)
        {
            await LoseAsync(folder);
        }

        await _lab.FinishEpisodesAsync(_watch, [_parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");

        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Equal((false, false), await SaidOfTheSecondAsync());
        // Whatever becomes of the file, it is still its owner's.
        Assert.Equal(!isMissing, File.Exists(_lab.Media.PathOf(Both)));

        await ScanAsync(folder);
        await ScanAsync(_managed);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task An_adopted_file_that_takes_the_place_of_a_missing_one_leaves_nothing_waited_for()
    {
        var folder = await AdoptBothAsync();
        await LoseAsync(folder);
        _lab.Media.Video("Harbour Watch/Season 01/Harbour Watch S01E01.mkv");

        await ScanAsync(folder);
        await _lab.AdoptEverythingAsync(folder);

        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Equal((false, false), await SaidOfTheSecondAsync());
    }

    [Fact]
    public async Task A_start_makes_the_catalogue_say_what_the_library_plays_once()
    {
        // What earlier versions left behind, in both directions.
        var film = await _lab.AddFilmAsync("Copper Sky", 2011, "103");
        await _lab.FinishDownloadAsync(film, "Copper.Sky.2011.1080p.BluRay.x264-GRP.mkv");
        await _lab.FinishEpisodesAsync(_watch, _parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");
        await _lab.FinishEpisodesAsync(_watch, [_parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");
        await _lab.WithAsync<CatalogDbContext>(async database =>
        {
            await database.Works.Where(work => work.Id == film)
                .ExecuteUpdateAsync(set => set.SetProperty(work => work.HasAsset, false).SetProperty(work => work.MissingFileCount, 1));
            await database.Episodes.Where(episode => episode.Id == _parts[0])
                .ExecuteUpdateAsync(set => set.SetProperty(episode => episode.HasAsset, false));
            await database.Episodes.Where(episode => episode.Id == _parts[1])
                .ExecuteUpdateAsync(set => set.SetProperty(episode => episode.HasAsset, true));
        });

        Assert.Equal(2, await CatchUpAsync());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Equal(0, await CatchUpAsync());

        // A mark for a file that nobody waits for.
        await _lab.WithAsync<CatalogDbContext>(database => database.Episodes.Where(episode => episode.Id == _parts[1])
            .ExecuteUpdateAsync(set => set.SetProperty(episode => episode.FileMissing, true)));
        Assert.Equal(1, await CatchUpAsync());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Equal(0, await CatchUpAsync());
        await _lab.AssertNothingWasDownloadedAsync();
    }

    /// <summary>Adopts a file with both episodes, from a folder of its own.</summary>
    private async Task<Guid> AdoptBothAsync()
    {
        _lab.Media.Video(Both);
        var folder = await _lab.AddFolderAsync();
        await ScanAsync(folder);
        await _lab.AdoptEverythingAsync(folder);
        Assert.Equal(MediaAssetState.Active, Assert.Single(await _lab.AssetsAsync()).State);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        return folder;
    }

    private async Task LoseAsync(Guid folder)
    {
        // Another file stays, or the folder would look like a disk that is not mounted.
        _lab.Media.Video("Copper Sky (2011)/Copper Sky (2011).mkv");
        File.Move(_lab.Media.PathOf(Both), _lab.PathOf("elsewhere"));
        await ScanAsync(folder);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Equal((false, true), await SaidOfTheSecondAsync());
    }

    private async Task ScanAsync(Guid folder)
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(folder);
    }

    private async Task<(bool HasAsset, bool FileMissing)> SaidOfTheSecondAsync()
    {
        var episode = (await _lab.EpisodesAsync(_watch))[1];
        return (episode.HasAsset, episode.FileMissing);
    }

    private async Task<int> CatchUpAsync()
    {
        var works = await _lab.WithAsync<MissingFileCatchUp, int>(catchUp => catchUp.RunAsync());
        await _lab.SettleAsync();
        return works;
    }

    private Task<int> GoalsAsync() =>
        _lab.WithAsync<AcquisitionDbContext, int>(database => database.Intents.CountAsync());
}
