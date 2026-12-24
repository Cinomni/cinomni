using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// What a file is believed to be, and when that belief is strong enough to act on. Whatever is not certain
/// waits for a person with the titles it could be; whatever a person decided stays decided.
/// </summary>
public sealed class IdentificationTests : IAsyncLifetime
{
    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_identification");
        _lab.Films.Add("101", "The Quiet Harbour", 1998, imdb: "tt0000101");
        _lab.Films.Add("102", "The Quiet Harbour", 2015);
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("104", "Salt", 2003, originalTitle: "Sel de l'Été");
        _lab.Films.Add("105", "Lantern Road", 1987);
        _lab.Films.Add("106", "Lantern Road Revisited", 1994);
        _lab.Shows.Add("201", "Northern Line", 2010, imdb: "tt0000201", seasons: [10, 10]);
        _lab.Shows.Add("202", "Twin Rivers", 1999, seasons: [5]);
        _lab.Shows.Add("203", "Twin Rivers", 2019, seasons: [5]);
        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Theory]
    // The title and the year, whatever the spelling.
    [InlineData("the.quiet.harbour.2015.720p.WEB-DL.x264-GRP.mkv", "tmdb:102")]
    [InlineData("Copper Sky (2011) [1080p]/copper sky.mkv", "tmdb:103")]
    [InlineData("Quiet Harbour, The (1998).mkv", "tmdb:101")]
    [InlineData("Sel de l'Ete (2003).mkv", "tmdb:104")]
    // An id in a name says it all, whoever numbers it.
    [InlineData("Whatever [tmdbid-103].mkv", "tmdb:103")]
    [InlineData("Whatever {imdb-tt0000101}/film.mkv", "tmdb:101")]
    [InlineData("A Show {tvdb-202}/Season 1/Episode S01E02.mkv", "tvdb:202")]
    // The year of a series may be left out when only one has the title.
    [InlineData("Northern Line/S02/Northern.Line.S02E03.mkv", "tvdb:201")]
    [InlineData("Northern Line/Season 2/2x03.mkv", "tvdb:201")]
    [InlineData("Twin Rivers (2019)/Season 01/Twin Rivers S01E01.mkv", "tvdb:203")]
    public async Task A_file_that_says_what_it_is_is_believed(string path, string expected)
    {
        _lab.Media.Video(path);

        await _lab.ScanAsync(_folder);

        var file = await _lab.FileAsync(path);
        Assert.Equal(
            (LibraryFileState.Matched, LibraryMatchConfidence.High, expected),
            (file.State, file.Confidence, $"{file.MatchProvider}:{file.MatchExternalId}"));
    }

    [Theory]
    [InlineData("The Quiet Harbour.mkv", LibraryReasons.NoYear, "tmdb:101 tmdb:102")]
    [InlineData("Copper Sky (2009).mkv", LibraryReasons.YearDiffers, "tmdb:103")]
    [InlineData("Copper Sky.mkv", LibraryReasons.NoYear, "tmdb:103")]
    [InlineData("Lantern Road (1994).mkv", null, "tmdb:105 tmdb:106")]
    [InlineData("Something Nobody Knows (2001).mkv", LibraryReasons.NoCandidate, "")]
    [InlineData("Twin Rivers/Season 1/Twin Rivers S01E01.mkv", LibraryReasons.SeveralCandidates, "tvdb:202 tvdb:203")]
    [InlineData("Whatever [tmdbid-999].mkv", LibraryReasons.UnknownId, "")]
    [InlineData("Copper Sky (2011) {tmdb-103} {tmdb-104}.mkv", LibraryReasons.ConflictingIds, null)]
    public async Task A_file_that_could_be_something_else_waits_with_what_it_could_be(string path, string? reason, string? candidates)
    {
        _lab.Media.Video(path);

        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);

        var file = await _lab.FileAsync(path);
        Assert.Equal(LibraryFileState.NeedsReview, file.State);
        Assert.NotEqual(LibraryMatchConfidence.High, file.Confidence);
        Assert.NotNull(file.Reason);
        Assert.NotNull(file.Detail);
        if (reason is not null)
        {
            Assert.Equal(reason, file.Reason);
        }

        if (candidates is not null)
        {
            Assert.Equal(
                candidates,
                string.Join(' ', file.ReadCandidates().Select(candidate => $"{candidate.Provider}:{candidate.ExternalId}").Order(StringComparer.Ordinal)));
        }

        Assert.Empty(await _lab.WorksAsync());
    }

    [Fact]
    public async Task What_a_folder_and_a_file_beside_it_say_has_to_agree()
    {
        const string Path = "Copper Sky (2011)/The.Quiet.Harbour.1998.1080p.mkv";
        _lab.Media.Video(Path);

        await _lab.ScanAsync(_folder);

        var file = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.NamesDisagree), (file.State, file.Reason));
    }

    [Fact]
    public async Task An_information_file_names_the_title_and_a_hostile_one_is_only_a_file()
    {
        _lab.Media.Video("a/movie.mkv");
        _lab.Media.Write("a/movie.nfo", "<movie><title>x</title><uniqueid type=\"tmdb\" default=\"true\">103</uniqueid></movie>");
        _lab.Media.Video("Lantern Road (1987)/lantern.mkv");
        _lab.Media.Write(
            "Lantern Road (1987)/lantern.nfo",
            "<!DOCTYPE movie [<!ENTITY x SYSTEM \"file:///etc/passwd\"><!ENTITY y \"&x;&x;\">]><movie><uniqueid type=\"tmdb\">&y;</uniqueid></movie>");

        await _lab.ScanAsync(_folder);

        var named = await _lab.FileAsync("a/movie.mkv");
        Assert.Equal((LibraryFileState.Matched, LibraryMatchSource.NfoId, "103"), (named.State, named.MatchSource, named.MatchExternalId));
        var hostile = await _lab.FileAsync("Lantern Road (1987)/lantern.mkv");
        Assert.Equal((LibraryFileState.Matched, LibraryMatchSource.Provider, "105"), (hostile.State, hostile.MatchSource, hostile.MatchExternalId));
    }

    [Fact]
    public async Task Three_hundred_episodes_are_one_question()
    {
        _lab.Shows.Add("300", "The Long Watch", 1985, seasons: [30, 30, 30, 30, 30, 30, 30, 30, 30, 30]);
        for (var season = 1; season <= 10; season++)
        {
            for (var episode = 1; episode <= 30; episode++)
            {
                _lab.Media.Video($"The Long Watch/Season {season:00}/The Long Watch - S{season:00}E{episode:00}.mkv");
            }
        }

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((300, 300), (scan.Seen, scan.Matched));
        Assert.Single(_lab.Shows.Searches);
        Assert.Empty(_lab.Films.Searches);

        // Adopting them asks for the record of the series, once.
        await _lab.AdoptEverythingAsync(_folder);
        Assert.Equal(300, (await _lab.AssetsAsync()).Count);
        Assert.Equal(["300"], _lab.Shows.Fetches);
        Assert.Single(_lab.Shows.Searches);
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_makes_a_file_wait_and_not_wrong()
    {
        _lab.Media.Video("Copper Sky (2011).mkv");
        _lab.Films.IsDown = true;

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal(LibraryScanState.Completed, scan.State);
        var file = await _lab.FileAsync("Copper Sky (2011).mkv");
        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.ProviderUnavailable), (file.State, file.Reason));

        // The next scan asks again, without reading the file a second time.
        _lab.Films.IsDown = false;
        _lab.Probe.Forget();
        await _lab.ScanAsync(_folder);

        file = await _lab.FileAsync("Copper Sky (2011).mkv");
        Assert.Equal((LibraryFileState.Matched, "103"), (file.State, file.MatchExternalId));
        Assert.Empty(_lab.Probe.Asked);
    }

    [Fact]
    public async Task Match_again_does_not_wait_for_a_scan()
    {
        _lab.Media.Video("Copper Sky (2011).mkv");
        _lab.Films.IsDown = true;
        await _lab.ScanAsync(_folder);
        _lab.Films.IsDown = false;

        var result = await _lab.ActAsync((actions, ids) => actions.MatchAgainAsync(ids), "Copper Sky (2011).mkv");

        Assert.Equal(1, result.Accepted);
        Assert.Equal(LibraryFileState.Matched, (await _lab.FileAsync("Copper Sky (2011).mkv")).State);
    }

    [Fact]
    public async Task Without_any_provider_a_film_can_be_adopted_by_its_name_and_a_series_cannot()
    {
        _lab.Films.IsAvailable = false;
        _lab.Shows.IsAvailable = false;
        _lab.Media.Video("Copper Sky (2011).mkv");
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E01.mkv");
        await _lab.ScanAsync(_folder);
        Assert.All(await _lab.FilesAsync(_folder), file =>
            Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.NoProvider), (file.State, file.Reason)));

        // Everything that is certain: nothing is.
        Assert.Equal(0, (await _lab.AdoptEverythingAsync(_folder)).Accepted);

        var chosen = await _lab.ActAsync(
            (actions, ids) => actions.AdoptAsync(ids), "Copper Sky (2011).mkv", "Northern Line/Season 01/Northern Line S01E01.mkv");

        Assert.Equal((1, "import.library_file_needs_answer"), (chosen.Accepted, Assert.Single(chosen.Skipped).Code));
        var film = await _lab.FileAsync("Copper Sky (2011).mkv");
        Assert.Equal((LibraryFileState.Registered, LibraryMatchSource.Administrator, true), (film.State, film.MatchSource, film.MatchLocked));
        var work = Assert.Single(await _lab.WorksAsync());
        Assert.Equal(("Copper Sky", 2011), (work.Title, work.Year));
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task What_a_person_decided_survives_every_later_scan()
    {
        const string Path = "Copper Sky (2011).mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        Assert.Equal("103", (await _lab.FileAsync(Path)).MatchExternalId);

        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "105")), Path);
        await AssertDecidedAsync(LibraryFileState.Matched);

        // An ordinary scan, one that finds other content, one that finds it under another name, and one
        // while the provider says something else.
        await _lab.ScanAsync(_folder);
        await AssertDecidedAsync(LibraryFileState.Matched);
        _lab.Media.Video(Path, seconds: 5000, content: "other content");
        await _lab.ScanAsync(_folder);
        await AssertDecidedAsync(LibraryFileState.Matched);
        await _lab.AdoptEverythingAsync(_folder);
        await _lab.ScanAsync(_folder);
        await AssertDecidedAsync(LibraryFileState.Registered);
        Assert.Equal("Lantern Road", Assert.Single(await _lab.WorksAsync()).Title);
        _lab.Media.Move(Path, "The Quiet Harbour (1998).mkv");
        await _lab.ScanAsync(_folder);
        var moved = await _lab.FileAsync("The Quiet Harbour (1998).mkv");
        Assert.Equal((LibraryFileState.Registered, true, "105"), (moved.State, moved.MatchLocked, moved.MatchExternalId));
        Assert.Equal("Lantern Road", Assert.Single(await _lab.WorksAsync()).Title);

        async Task AssertDecidedAsync(LibraryFileState state)
        {
            var file = await _lab.FileAsync(Path);
            Assert.Equal(
                (state, true, LibraryMatchSource.Administrator, "105"),
                (file.State, file.MatchLocked, file.MatchSource, file.MatchExternalId));
        }
    }

    [Theory]
    [InlineData(99_999_999)]
    [InlineData(-5)]
    [InlineData(1500)]
    public async Task A_title_typed_in_by_hand_with_an_impossible_year_is_refused_and_creates_nothing(int year)
    {
        const string Path = "Untitled Thing.mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        var id = (await _lab.FileAsync(Path)).Id;

        var refused = await _lab.WithAsync<LibraryFileActions, Result<LibraryActionResult>>(
            actions => actions.AssignAsync([id], new LibraryAssignment(LibraryFileKind.Movie, Title: "Zed", Year: year), adopt: true));

        Assert.True(refused.IsFailure);
        Assert.Equal("import.library_year_invalid", refused.Error.Code);
        Assert.NotEqual(LibraryFileState.Registered, (await _lab.FileAsync(Path)).State);
        Assert.DoesNotContain(await _lab.WorksAsync(), work => work.Title == "Zed");
    }

    [Fact]
    public async Task An_episode_that_no_name_gives_away_can_be_said_by_hand()
    {
        const string Path = "Northern Line/the one with the bridge.mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        Assert.Equal(LibraryFileState.NeedsReview, (await _lab.FileAsync(Path)).State);
        var assignment = new LibraryAssignment(LibraryFileKind.Series, Provider: "tvdb", ExternalId: "201");

        var id = (await _lab.FileAsync(Path)).Id;
        var incomplete = await _lab.WithAsync<LibraryFileActions, Result<LibraryActionResult>>(actions => actions.AssignAsync([id], assignment));
        Assert.Contains(
            "import.library_episodes_required",
            incomplete.IsFailure ? [incomplete.Error.Code] : incomplete.Value.Skipped.Select(skipped => skipped.Code));

        await _lab.ActAsync((actions, ids) => actions.AssignAsync(ids, assignment with { Season = 2, Episodes = [4, 5] }, adopt: true), Path);

        var file = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.Registered, 2, 2), (file.State, file.SeasonNumber, file.UnitIds.Length));
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task Saying_again_what_a_file_in_the_library_is_leaves_it_there()
    {
        const string Path = "Northern Line/Season 01/Northern Line S01E01.mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.Registered, false), (before.State, before.MatchLocked));

        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, Provider: _lab.Shows.Name, ExternalId: "201"), adopt: true),
            Path);

        var file = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.Registered, true, before.AssetId), (file.State, file.MatchLocked, file.AssetId));
        Assert.Equal(before.UnitIds, file.UnitIds);
        Assert.Equal(Cinomni.Library.Contracts.MediaAssetState.Active, (await _lab.AssetAsync(file.AssetId)).State);
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task A_file_said_to_hold_fewer_episodes_is_not_a_copy_of_itself()
    {
        const string Path = "Northern Line/Season 01/Northern Line S01E01-E02.mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.Registered, 2), (before.State, before.UnitIds.Length));

        var assignment = new LibraryAssignment(LibraryFileKind.Series, Provider: _lab.Shows.Name, ExternalId: "201", Season: 1, Episodes: [1]);
        await _lab.ActAsync((actions, ids) => actions.AssignAsync(ids, assignment), Path);

        var file = await _lab.FileAsync(Path);
        Assert.Equal(LibraryFileState.Registered, file.State);
        Assert.Equal(before.UnitIds[0], Assert.Single(file.UnitIds));
        Assert.NotEqual(Cinomni.Library.Contracts.MediaAssetState.Active, (await _lab.AssetAsync(before.AssetId)).State);
        Assert.Equal(Cinomni.Library.Contracts.MediaAssetState.Active, (await _lab.AssetAsync(file.AssetId)).State);
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task Naming_one_episode_proposes_the_same_series_for_the_ones_still_waiting()
    {
        _lab.Shows.Add("88", "The Night Shift", 2005, seasons: [3]);
        for (var episode = 1; episode <= 3; episode++)
        {
            _lab.Media.Video(Episode(episode));
        }

        const string Other = "Another Shift/Season 01/Another Shift - S01E01.mkv";
        _lab.Media.Video(Other);
        await _lab.ScanAsync(_folder);
        var waiting = await _lab.FileAsync(Episode(2));
        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.NoCandidate), (waiting.State, waiting.Reason));
        var other = await _lab.FileAsync(Other);

        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, Provider: _lab.Shows.Name, ExternalId: "88"), adopt: true),
            Episode(1));

        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync(Episode(1))).State);
        foreach (var episode in new[] { 2, 3 })
        {
            var file = await _lab.FileAsync(Episode(episode));
            // A proposal: only the file that was named was asked to be part of the library.
            Assert.Equal(
                (LibraryFileState.Matched, "88", 1, episode, false),
                (file.State, file.MatchExternalId, file.SeasonNumber, Assert.Single(file.EpisodeNumbers), file.MatchLocked));
        }

        Assert.Equal(other.Version, (await _lab.FileAsync(Other)).Version);

        static string Episode(int number) => $"The Night Shift (US)/Season 01/The Night Shift (US) - S01E0{number}.mkv";
    }

    [Fact]
    public async Task A_file_in_the_library_as_the_wrong_title_is_corrected_and_starts_again()
    {
        const string Path = "Copper Sky (2011).mkv";
        _lab.Media.Video(Path);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Path);

        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "105")), Path);

        var file = await _lab.FileAsync(Path);
        Assert.Equal(LibraryFileState.Registered, file.State);
        Assert.NotEqual(before.AssetId, file.AssetId);
        Assert.NotEqual(before.WorkId, file.WorkId);
        Assert.Equal(Cinomni.Library.Contracts.MediaAssetState.Removed, (await _lab.AssetAsync(before.AssetId)).State);
        Assert.Equal(Cinomni.Library.Contracts.MediaAssetState.Active, (await _lab.AssetAsync(file.AssetId)).State);
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task A_series_whose_episodes_never_arrive_ends_with_an_explanation()
    {
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E01.mkv");
        await _lab.ScanAsync(_folder);
        _lab.Shows.RecordsAreDown = true;
        await _lab.AdoptEverythingAsync(_folder);
        var file = await _lab.FileAsync("Northern Line/Season 01/Northern Line S01E01.mkv");
        Assert.Equal((LibraryFileState.Adopting, LibraryReasons.WaitingForEpisodes), (file.State, file.Reason));

        for (var wait = 0; wait < 60 && file.State == LibraryFileState.Adopting; wait++)
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(30));
            await _lab.SettleAsync();
            file = await _lab.FileAsync("Northern Line/Season 01/Northern Line S01E01.mkv");
        }

        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.StructureUnavailable), (file.State, file.Reason));

        // It is not stuck: once the provider works, adopting it again is all it takes.
        _lab.Shows.RecordsAreDown = false;
        await _lab.ActAsync((actions, ids) => actions.MatchAgainAsync(ids), "Northern Line/Season 01/Northern Line S01E01.mkv");
        await _lab.AdoptEverythingAsync(_folder);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync("Northern Line/Season 01/Northern Line S01E01.mkv")).State);
    }

    [Fact]
    public async Task An_episode_the_series_does_not_have_is_for_a_person_to_solve()
    {
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E01.mkv");
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E99.mkv");
        await _lab.ScanAsync(_folder);

        await _lab.AdoptEverythingAsync(_folder);

        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync("Northern Line/Season 01/Northern Line S01E01.mkv")).State);
        var unknown = await _lab.FileAsync("Northern Line/Season 01/Northern Line S01E99.mkv");
        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.EpisodeUnknown), (unknown.State, unknown.Reason));
        Assert.Single(await _lab.AssetsAsync());
    }
}
