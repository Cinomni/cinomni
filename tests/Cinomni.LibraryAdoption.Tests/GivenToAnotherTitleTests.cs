using Cinomni.Catalog.Contracts;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// An imported file that somebody gave to another title, or left out, belongs to the title it was given to or
/// to nobody. It stays theirs when either title goes, and also when the library never played it for the second.
/// </summary>
public sealed class GivenToAnotherTitleTests : IAsyncLifetime
{
    private const string CopperRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string LanternRelease = "Lantern.Road.1987.1080p.BluRay.x264-GRP";
    private const string Copper = $"{CopperRelease}/{CopperRelease}.mkv";
    private const string Lantern = $"{LanternRelease}/{LanternRelease}.mkv";
    private const string First = "Northern Line (2010)/Season 01/Northern Line - S01E01 - Part 1.mkv";
    private const string Second = "Northern Line (2010)/Season 01/Northern Line - S01E02 - Part 2.mkv";
    private const string Both = "Northern Line (2010)/Season 01/Northern Line - S01E01-E02 - Part 1.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _copper;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_given");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    // -- never deleted with the wrong title -------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_extra_copy_of_a_title_that_was_removed_does_not_go_with_the_one_it_was_imported_for(bool isLeftOut)
    {
        await ImportCopperAsync();
        var lantern = await ImportLanternAsync();
        await ScanAsync();
        await _lab.ActAsync(ToLanternRoad, Copper);
        Assert.Equal((LibraryFileState.Duplicate, lantern), await SaidOfAsync(Copper));
        if (isLeftOut)
        {
            await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), Copper);
        }

        await _lab.RemoveWorkAsync(lantern, deleteFiles: false);
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.True(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
    }

    [Fact]
    public async Task A_file_that_was_corrected_and_left_out_before_anybody_registered_it_stays()
    {
        await ImportCopperAsync();
        await ScanAsync();
        var id = (await _lab.FileAsync(Copper)).Id;
        await _lab.WithAsync<LibraryFileActions>(async actions =>
        {
            Assert.True((await ToLanternRoad(actions, [id])).IsSuccess);
            Assert.True((await actions.IgnoreAsync([id])).IsSuccess);
        });
        await _lab.SettleAsync();

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.True(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
    }

    [Fact]
    public async Task An_episode_that_was_given_to_a_film_does_not_go_with_its_series()
    {
        var (show, _) = await ImportSeasonAsync();
        var lantern = await ImportLanternAsync();
        await ScanAsync();
        await _lab.ActAsync(ToLanternRoad, Second);

        await _lab.RemoveWorkAsync(lantern, deleteFiles: false);
        await _lab.RemoveWorkAsync(show, deleteFiles: true);

        Assert.False(IsThere(First));
        Assert.True(IsThere(Second));
        await AssertDeletionsAreDoneAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_was_left_out_does_not_go_with_its_title(bool isScannedBetween)
    {
        await ImportCopperAsync();
        await ScanAsync();
        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), Copper);
        if (isScannedBetween)
        {
            await ScanAsync();
        }

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.True(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
        await ScanAsync();
        var file = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Ignored, LibraryReasons.LeftOut), (file.State, file.Reason));
        Assert.Empty(await _lab.WorksAsync());
    }

    [Fact]
    public async Task A_file_a_title_let_go_of_before_that_was_on_record_stays()
    {
        // Whose it was is a thing earlier versions did not write down, and nobody can say it now.
        await ImportCopperAsync();
        await ScanAsync();
        await _lab.WithAsync<LibraryWorkRelease>(release => release.ReleaseAsync(_copper, filesDeleted: true));
        await _lab.WithAsync<ImportDbContext>(database => database.Database.ExecuteSqlRawAsync(
            "UPDATE import.library_files SET let_go_by_work_id = NULL"));

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.True(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
    }

    // -- and always with its own ------------------------------------------------------------------

    [Fact]
    public async Task A_file_that_was_corrected_there_and_back_goes_with_its_title()
    {
        await ImportCopperAsync();
        await ScanAsync();
        await _lab.ActAsync(ToLanternRoad, Copper);
        await _lab.ActAsync(ToCopperSky, Copper);
        var lantern = Assert.Single(await _lab.WorksAsync(), work => work.Title == "Lantern Road").Id;

        await _lab.RemoveWorkAsync(lantern, deleteFiles: true);
        Assert.True(IsThere(Copper));
        Assert.Equal(Copper, await _lab.PlayedForAsync(_copper));

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.False(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_extra_copy_that_was_given_to_a_title_goes_with_that_title(bool isScannedBefore)
    {
        await ImportCopperAsync();
        var lantern = await ImportLanternAsync();
        await ScanAsync();
        await _lab.ActAsync(ToLanternRoad, Copper);
        if (isScannedBefore)
        {
            await ScanAsync();
        }

        await _lab.RemoveWorkAsync(lantern, deleteFiles: true);

        Assert.False(IsThere(Lantern));
        Assert.False(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
        await ScanAsync();
        Assert.Empty(await _lab.FilesAsync(_managed));
        Assert.Equal(["Copper Sky"], (await _lab.WorksAsync()).Select(work => work.Title));
    }

    [Fact]
    public async Task What_a_scan_only_takes_for_a_title_does_not_go_with_it()
    {
        // Removed without its files, and one of them taken back: until somebody accepts it, it is a proposal.
        await ImportCopperAsync();
        await ScanAsync();
        await _lab.RemoveWorkAsync(_copper, deleteFiles: false);
        var again = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.ActAsync((actions, ids) => actions.RestoreAsync(ids), Copper);
        await ScanAsync();
        Assert.Equal((LibraryFileState.Matched, again), await SaidOfAsync(Copper));

        await _lab.RemoveWorkAsync(again, deleteFiles: true);

        Assert.True(IsThere(Copper));
        await AssertDeletionsAreDoneAsync();
    }

    // -- one asset for one title ------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_episode_that_a_file_of_two_replaced_plays_for_the_film_it_is_given_to(int scans)
    {
        var (show, episodes) = await ImportSeasonAsync();
        await PlayBothFromOneFileAsync(show, episodes);
        await ScanTimesAsync(scans);

        await _lab.ActAsync(ToLanternRoad, First);

        var lantern = Assert.Single(await _lab.WorksAsync(), work => work.Title == "Lantern Road").Id;
        Assert.Equal(First, await _lab.PlayedForAsync(lantern));
        Assert.All(episodes, episode => Assert.Equal(Both, _lab.PlayedForAsync(episode).GetAwaiter().GetResult()));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        await _lab.RemoveWorkAsync(show, deleteFiles: true);
        await ScanAsync();
        Assert.Equal(First, await _lab.PlayedForAsync(lantern));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    // -- while the library has not heard of it yet ------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scan_does_not_undo_a_correction_the_library_has_not_heard_of(bool isAdopted)
    {
        await ImportCopperAsync();
        await ScanAsync();
        var id = (await _lab.FileAsync(Copper)).Id;
        await _lab.WithAsync<LibraryFileActions>(async actions => Assert.True((await ToLanternRoad(actions, [id])).IsSuccess));
        while (isAdopted && await _lab.AdoptStepAsync())
        {
        }

        await ScanWithoutDeliveringAsync();

        var file = await _lab.FileAsync(Copper);
        Assert.Equal(("Lantern Road", true), (file.MatchTitle, file.MatchLocked));
        Assert.Equal(isAdopted ? LibraryFileState.Registered : LibraryFileState.Adopting, file.State);

        await _lab.SettleAsync();
        await ScanAsync();
        var lantern = Assert.Single(await _lab.WorksAsync(), work => work.Title == "Lantern Road").Id;
        Assert.Equal(Copper, await _lab.PlayedForAsync(lantern));
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.True(IsThere(Copper));
        Assert.Equal(Copper, await _lab.PlayedForAsync(lantern));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task A_scan_does_not_undo_a_correction_to_a_title_that_has_a_file()
    {
        await ImportCopperAsync();
        var lantern = await ImportLanternAsync();
        await ScanAsync();
        var id = (await _lab.FileAsync(Copper)).Id;
        await _lab.WithAsync<LibraryFileActions>(async actions => Assert.True((await ToLanternRoad(actions, [id])).IsSuccess));
        while (await _lab.AdoptStepAsync())
        {
        }

        await ScanWithoutDeliveringAsync();
        Assert.Equal((LibraryFileState.Duplicate, lantern), await SaidOfAsync(Copper));

        await _lab.SettleAsync();
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.True(IsThere(Copper));
    }

    [Fact]
    public async Task A_scan_does_not_take_back_a_file_that_was_just_left_out()
    {
        await ImportCopperAsync();
        await ScanAsync();
        var id = (await _lab.FileAsync(Copper)).Id;
        await _lab.WithAsync<LibraryFileActions>(async actions => Assert.True((await actions.IgnoreAsync([id])).IsSuccess));

        await ScanWithoutDeliveringAsync();
        await _lab.SettleAsync();
        await ScanAsync();

        var file = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Ignored, LibraryReasons.LeftOut), (file.State, file.Reason));
        Assert.Null(await _lab.PlayedForAsync(_copper));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_film_that_is_downloaded_again_after_its_file_was_left_out_plays(bool isCorrectedFirst)
    {
        await ImportCopperAsync();
        await ScanAsync();
        if (isCorrectedFirst)
        {
            await _lab.ActAsync(ToLanternRoad, Copper);
            await _lab.ActAsync(ToCopperSky, Copper);
        }

        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), Copper);
        await ScanAsync();
        await _lab.FinishDownloadAsync(_copper, $"again/{CopperRelease}.mkv", height: 2160);

        for (var scan = 0; scan < 3; scan++)
        {
            await ScanAsync();
            var played = await _lab.PlayedForAsync(_copper);
            Assert.NotNull(played);
            var file = await _lab.FileAsync(played);
            Assert.Equal((LibraryFileState.Registered, _copper), (file.State, file.WorkId));
        }

        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task An_import_that_took_the_place_of_a_file_is_recognised_at_once()
    {
        await ImportCopperAsync();
        var lantern = await ImportLanternAsync();
        await ScanAsync();
        await _lab.FinishDownloadAsync(lantern, $"again/{LanternRelease}.mkv", height: 2160);

        await ScanAsync();

        var file = await _lab.FileAsync(Lantern);
        var asset = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active && asset.WorkId == lantern);
        Assert.Equal((LibraryFileState.Registered, asset.Id, LibraryFileOrigin.Imported), (file.State, file.AssetId, file.Origin));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private bool IsThere(string relativePath) => File.Exists(_lab.Managed.PathOf(relativePath));

    private static Task<Result<LibraryActionResult>> ToLanternRoad(LibraryFileActions actions, IReadOnlyCollection<Guid> ids) =>
        actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "105"), adopt: true);

    private static Task<Result<LibraryActionResult>> ToCopperSky(LibraryFileActions actions, IReadOnlyCollection<Guid> ids) =>
        actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "103"), adopt: true);

    private async Task ImportCopperAsync()
    {
        _copper = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.FinishDownloadAsync(_copper, $"{CopperRelease}.mkv");
        Assert.True(IsThere(Copper));
    }

    private async Task<Guid> ImportLanternAsync()
    {
        var lantern = await _lab.AddFilmAsync("105", "Lantern Road", 1987);
        await _lab.FinishDownloadAsync(lantern, $"{LanternRelease}.mkv");
        Assert.True(IsThere(Lantern));
        return lantern;
    }

    private async Task<(Guid Show, Guid[] Episodes)> ImportSeasonAsync()
    {
        var show = await _lab.AddShowAsync("Northern Line", 2010, "201");
        var episodes = (await _lab.EpisodesAsync(show)).Select(episode => episode.Id).ToArray();
        await _lab.FinishEpisodesAsync(
            show, episodes, "Northern.Line.S01.1080p.BluRay.x264-GRP", "Northern.Line.S01E01.1080p.mkv", "Northern.Line.S01E02.1080p.mkv");
        Assert.True(IsThere(First) && IsThere(Second));
        return (show, episodes);
    }

    /// <summary>The administrator plays a file that holds both episodes instead of the two that were imported.</summary>
    private async Task PlayBothFromOneFileAsync(Guid show, IReadOnlyList<Guid> episodes)
    {
        _lab.Managed.Video(Both, height: 2160);
        await ScanAsync();
        await _lab.ActAsync((actions, ids) => actions.UseCopyAsync(ids.Single()), Both);
        Assert.All(episodes, episode => Assert.Equal(Both, _lab.PlayedForAsync(episode).GetAwaiter().GetResult()));
        Assert.Equal((LibraryFileState.Duplicate, show), await SaidOfAsync(First));
    }

    private async Task<(LibraryFileState State, Guid? WorkId)> SaidOfAsync(string relativePath)
    {
        var file = await _lab.FileAsync(relativePath);
        return (file.State, file.WorkId);
    }

    private async Task ScanAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(_managed)).State);
    }

    private async Task ScanTimesAsync(int scans)
    {
        for (var scan = 0; scan < scans; scan++)
        {
            await ScanAsync();
        }
    }

    /// <summary>A scan that is done before anything the modules told one another has arrived.</summary>
    private async Task ScanWithoutDeliveringAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        var scan = await _lab.RequestScanAsync(_managed);
        while (await _lab.ScanStepAsync())
        {
        }

        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanOfAsync(scan)).State);
    }

    /// <summary>A file that is kept on purpose is not a failure.</summary>
    private async Task AssertDeletionsAreDoneAsync() =>
        Assert.All(
            await _lab.WithAsync<OperationsDbContext, List<QueuedCommand>>(database => database.Commands.AsNoTracking()
                .Where(command => command.CommandType == "import.delete-work-files").ToListAsync()),
            command => Assert.Equal((CommandState.Completed, 1), (command.State, command.Attempts)));
}
