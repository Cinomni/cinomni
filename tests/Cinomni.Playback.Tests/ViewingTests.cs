using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Everyday viewing against a real PostgreSQL: the watched state a viewer can trust, marking it by hand,
/// which episode comes next, continue watching and history, the position surviving late reports, and the
/// tracks following the viewer from one episode to the next.
/// </summary>
public sealed class ViewingTests : IAsyncLifetime
{
    private const long Duration = 1000;
    private const string SeriesTitle = "Night Shift";

    private readonly FakeMediaEncoder _encoder = new();
    private readonly FakeMediaFiles _files = new();
    private ServiceProvider _provider = null!;
    private WorkId _workId;
    private IReadOnlyList<EpisodeSummary> _episodes = [];
    private IReadOnlyList<EpisodeSummary> _specials = [];
    private int _pathCounter;

    public async Task InitializeAsync()
    {
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_viewing", _encoder, files: _files);

        await using var scope = _provider.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogCommands>();
        _workId = (await catalog.AddSeriesAsync(SeriesTitle, 2010, [new ExternalId(MetadataProvider.Tvdb, "4242")])).Value;
        await catalog.SyncSeriesStructureAsync(_workId.Value, new SeriesStructure(
            Uuid7.New(),
            "tvdb",
            [new SeasonStructureInput(0), new SeasonStructureInput(1), new SeasonStructureInput(2)],
            [
                new EpisodeStructureInput(0, 1, "Behind the scenes"),
                new EpisodeStructureInput(0, 2, "Outtakes"),
                new EpisodeStructureInput(1, 1, "One"),
                new EpisodeStructureInput(1, 2, "Two"),
                new EpisodeStructureInput(1, 3, "Three"),
                new EpisodeStructureInput(2, 1, "Four"),
                new EpisodeStructureInput(2, 2, "Five"),
            ]));
        var all = await scope.ServiceProvider.GetRequiredService<ICatalogSeriesQuery>().GetAllEpisodesAsync(_workId);
        _specials = [.. all.Where(e => e.SeasonNumber == 0).OrderBy(e => e.Number)];
        _episodes = [.. all.Where(e => e.SeasonNumber != 0).OrderBy(e => e.SeasonNumber).ThenBy(e => e.Number)];
        Assert.Equal(5, _episodes.Count);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    // -- watched state ---------------------------------------------------------------------------

    [Fact]
    public async Task Finishing_a_title_again_counts_once_and_a_half_way_watch_keeps_the_count()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);

        await WatchAsync(viewer, asset, 960); // finished: 1
        await WatchAsync(viewer, asset, 400); // again, left in the middle
        var middle = await ProgressAsync(viewer, asset);
        await WatchAsync(viewer, asset, 970); // finished again: 2, once
        var again = await ProgressAsync(viewer, asset);

        Assert.False(middle!.Played);
        Assert.True(middle.Resumable);
        Assert.Equal(1, middle.PlayCount);
        Assert.NotNull(middle.FinishedAt); // once finished, still said
        Assert.True(again!.Played);
        Assert.False(again.Resumable);
        Assert.Equal(2, again.PlayCount);
    }

    [Fact]
    public async Task Credits_reports_after_the_session_completed_do_not_count_the_title_twice()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        var ticket = await OpenAsync(viewer, asset);

        await ReportAsync(viewer, ticket, 920);
        await ReportAsync(viewer, ticket, 960);
        await ReportAsync(viewer, ticket, 990);

        Assert.Equal(1, (await ProgressAsync(viewer, asset))!.PlayCount);
    }

    [Fact]
    public async Task A_finished_title_starts_from_the_beginning_and_a_half_way_one_resumes()
    {
        var viewer = Member();
        var finished = await EpisodeAsync(0);
        var half = await EpisodeAsync(1);
        await WatchAsync(viewer, finished, 960);
        await WatchAsync(viewer, half, 400);

        Assert.Equal(0, (await OpenAsync(viewer, finished)).ResumePositionTicks);
        Assert.Equal(400, (await OpenAsync(viewer, half)).ResumePositionTicks);

        // watched again and left in the middle: resumes there
        await WatchAsync(viewer, finished, 300);
        Assert.Equal(300, (await OpenAsync(viewer, finished)).ResumePositionTicks);
    }

    [Fact]
    public async Task Marking_watched_and_unwatched_is_idempotent_and_keeps_the_count()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        await WatchAsync(viewer, asset, 400);

        var first = await SetPlayedAsync(viewer, [asset], true);
        var storedFirst = await ProgressAsync(viewer, asset);
        var second = await SetPlayedAsync(viewer, [asset], true);
        var storedSecond = await ProgressAsync(viewer, asset);
        var undone = await SetPlayedAsync(viewer, [asset], false);
        var storedUndone = await ProgressAsync(viewer, asset);
        var undoneAgain = await SetPlayedAsync(viewer, [asset], false);
        var storedUndoneAgain = await ProgressAsync(viewer, asset);

        Assert.True(first.Single().Played);
        Assert.Equal(0, first.Single().PositionTicks); // plays again from the start
        Assert.Equal(1, second.Single().PlayCount); // saying it twice counts once
        Assert.Equal(storedFirst!.UpdatedAt, storedSecond!.UpdatedAt);
        Assert.False(undone.Single().Played);
        Assert.Equal(0, undone.Single().PositionTicks);
        Assert.Equal(1, undoneAgain.Single().PlayCount);
        Assert.Equal(storedUndone!.UpdatedAt, storedUndoneAgain!.UpdatedAt);
    }

    [Fact]
    public async Task Marking_a_season_changes_each_file_and_leaves_other_viewers_alone()
    {
        var viewer = Member();
        var other = Member();
        var assets = new List<Guid> { await EpisodeAsync(0), await EpisodeAsync(1), await EpisodeAsync(2) };
        await WatchAsync(other, assets[0], 960);

        var marked = await SetPlayedAsync(viewer, assets, true);

        Assert.Equal(3, marked.Count);
        Assert.All(marked, p => Assert.True(p.Played));
        Assert.Equal(3, (await Query(q => q.GetProgressForAssetsAsync(new Viewer(viewer.UserId, IsAdministrator: true), assets))).Count(p => p.Played));
        Assert.Single(await Query(q => q.GetProgressForAssetsAsync(new Viewer(other.UserId, IsAdministrator: true), assets)));
    }

    [Fact]
    public async Task Marking_a_title_the_viewer_may_not_see_changes_nothing_and_says_nothing()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var collections = scope.ServiceProvider.GetRequiredService<ICollectionAdministration>();
            var shelf = await collections.CreateAsync("Hidden", CollectionKind.Series, CollectionAccessMode.Restricted);
            await collections.MoveWorkAsync(_workId, shelf.Value);
        }

        var hidden = await SetPlayedAsync(viewer, [asset, Uuid7.New()], true);

        Assert.Empty(hidden);
        Assert.Null(await ProgressAsync(viewer, asset));
    }

    [Fact]
    public async Task The_last_action_wins_when_a_session_is_still_open_on_the_file()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        var ticket = await OpenAsync(viewer, asset);
        await ReportAsync(viewer, ticket, 300);

        await SetPlayedAsync(viewer, [asset], true); // marked while it plays
        Assert.True((await ProgressAsync(viewer, asset))!.Played);

        await ReportAsync(viewer, ticket, 350); // the open session reports afterwards: the later word
        var afterReport = await ProgressAsync(viewer, asset);
        Assert.False(afterReport!.Played);
        Assert.Equal(350, afterReport.PositionTicks);

        await SetPlayedAsync(viewer, [asset], false); // and a later mark wins over that
        Assert.False((await ProgressAsync(viewer, asset))!.Resumable);
    }

    // -- stale and out-of-order reports ----------------------------------------------------------

    [Fact]
    public async Task A_late_report_from_an_older_session_does_not_move_a_newer_position_back()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        var phone = await OpenAsync(viewer, asset);
        await ReportAsync(viewer, phone, 200);
        await Task.Delay(20); // the television opens later
        var television = await OpenAsync(viewer, asset);
        await ReportAsync(viewer, television, 600);

        await ReportAsync(viewer, phone, 250); // arrives late

        Assert.Equal(600, (await ProgressAsync(viewer, asset))!.PositionTicks);
        // the newer session keeps writing
        await ReportAsync(viewer, television, 650);
        Assert.Equal(650, (await ProgressAsync(viewer, asset))!.PositionTicks);
    }

    [Fact]
    public async Task A_report_that_repeats_or_precedes_one_already_applied_is_left_out()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        var ticket = await OpenAsync(viewer, asset);

        await ReportAsync(viewer, ticket, 300, sequence: 5);
        await ReportAsync(viewer, ticket, 100, sequence: 4); // overtaken by the one above
        await ReportAsync(viewer, ticket, 100, sequence: 5); // a repeat
        Assert.Equal(300, (await ProgressAsync(viewer, asset))!.PositionTicks);

        await ReportAsync(viewer, ticket, 200, sequence: 6); // the viewer seeked back: a later report still counts
        Assert.Equal(200, (await ProgressAsync(viewer, asset))!.PositionTicks);
        await ReportAsync(viewer, ticket, 210); // a client that sends no counter is judged by arrival
        Assert.Equal(210, (await ProgressAsync(viewer, asset))!.PositionTicks);
    }

    [Fact]
    public async Task Two_reports_landing_together_both_leave_a_consistent_row()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);
        var ticket = await OpenAsync(viewer, asset);

        // The player's last report and its stop land at the same moment when it unmounts.
        await Task.WhenAll(
            ReportAsync(viewer, ticket, 400, sequence: 1),
            ReportAsync(viewer, ticket, 410, sequence: 2),
            StopAsync(viewer, ticket));

        var progress = await ProgressAsync(viewer, asset);
        Assert.NotNull(progress);
        Assert.InRange(progress.PositionTicks, 400, 410);
    }

    // -- the file is not there -------------------------------------------------------------------

    [Fact]
    public async Task A_file_that_is_gone_opens_no_session_and_starts_no_ffmpeg()
    {
        var asset = await EpisodeAsync(0, path: "/data/library/gone.mkv");
        _files.Remove("/data/library/gone.mkv");

        var result = await RequestAsync(Member(), asset);
        var admin = await RequestAsync(new Viewer(Uuid7.New(), IsAdministrator: true), asset);

        Assert.True(result.IsFailure);
        Assert.Equal(PlaybackErrors.SourceMissing, result.Error.Code);
        Assert.DoesNotContain("scan", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PlaybackErrors.SourceMissing, admin.Error.Code);
        Assert.Contains("scan", admin.Error.Message, StringComparison.OrdinalIgnoreCase);
        await using var scope = _provider.CreateAsyncScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().Sessions
            .CountAsync(s => s.AssetId == asset));
        Assert.Empty(_encoder.Requests);
    }

    // -- next episode ----------------------------------------------------------------------------

    [Fact]
    public async Task Next_up_follows_the_episode_after_the_last_one_watched_not_the_first_unwatched()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[3], 960); // skipped the first three, finished S02E01

        var next = await Query(q => q.GetNextUpAsync(viewer, _workId.Value));

        Assert.Equal(_episodes[4].Id.Value, next!.UnitId);
    }

    [Fact]
    public async Task Next_up_prefers_the_episode_left_half_way_and_resumes_it()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[0], 960);
        await WatchAsync(viewer, assets[1], 960);
        await WatchAsync(viewer, assets[2], 400);

        var next = await Query(q => q.GetNextUpAsync(viewer, _workId.Value));

        Assert.Equal(_episodes[2].Id.Value, next!.UnitId);
        Assert.Equal(400, next.ResumePositionTicks);
    }

    [Fact]
    public async Task Next_up_steps_over_a_gap_in_the_library()
    {
        var viewer = Member();
        var first = await EpisodeAsync(0);
        var third = await EpisodeAsync(2); // episode two has no file
        await WatchAsync(viewer, first, 960);

        var next = await Query(q => q.GetNextUpAsync(viewer, _workId.Value));

        Assert.Equal(third, next!.AssetId);
    }

    [Fact]
    public async Task Next_up_wraps_to_the_first_unwatched_when_the_last_watched_is_the_last_episode()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[1], 960);
        await WatchAsync(viewer, assets[4], 960); // the last, most recent

        var next = await Query(q => q.GetNextUpAsync(viewer, _workId.Value));

        Assert.Equal(_episodes[0].Id.Value, next!.UnitId);
    }

    [Fact]
    public async Task Next_up_is_null_once_every_episode_is_finished()
    {
        var viewer = Member();
        foreach (var asset in await AllEpisodesAsync())
        {
            await WatchAsync(viewer, asset, 960);
        }

        Assert.Null(await Query(q => q.GetNextUpAsync(viewer, _workId.Value)));
    }

    [Fact]
    public async Task A_multi_episode_file_is_offered_once_and_the_next_one_follows_its_last_episode()
    {
        var viewer = Member();
        var pair = await RegisterAsync(_workId.Value, [_episodes[0].Id.Value, _episodes[1].Id.Value], "pair");
        var third = await EpisodeAsync(2);
        await WatchAsync(viewer, pair, 960);

        var nextUp = await Query(q => q.GetNextUpAsync(viewer, _workId.Value));
        var after = await Query(q => q.GetNextAfterAsync(viewer, pair));

        Assert.Equal(third, nextUp!.AssetId);
        Assert.Equal(third, after!.AssetId);
        Assert.Equal(3, after.EpisodeNumber);
    }

    [Fact]
    public async Task Next_after_ignores_what_has_been_reported_and_whether_the_next_one_was_watched()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[1], 960); // the next one was watched before

        var after = await Query(q => q.GetNextAfterAsync(viewer, assets[0])); // nothing reported for assets[0]

        Assert.Equal(assets[1], after!.AssetId);
        Assert.Equal(0, after.ResumePositionTicks);
    }

    [Fact]
    public async Task Next_after_crosses_seasons_but_never_into_or_out_of_specials()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        var special1 = await RegisterAsync(_workId.Value, [_specials[0].Id.Value], "sp1");
        var special2 = await RegisterAsync(_workId.Value, [_specials[1].Id.Value], "sp2");

        Assert.Equal(_episodes[3].Id.Value, (await Query(q => q.GetNextAfterAsync(viewer, assets[2])))!.UnitId);
        Assert.Null(await Query(q => q.GetNextAfterAsync(viewer, assets[4]))); // the last numbered one
        Assert.Equal(special2, (await Query(q => q.GetNextAfterAsync(viewer, special1)))!.AssetId);
        Assert.Null(await Query(q => q.GetNextAfterAsync(viewer, special2)));
    }

    [Fact]
    public async Task Previous_before_goes_back_across_seasons_never_into_specials_and_skips_the_file_itself()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        var special1 = await RegisterAsync(_workId.Value, [_specials[0].Id.Value], "sp1");
        var special2 = await RegisterAsync(_workId.Value, [_specials[1].Id.Value], "sp2");

        Assert.Equal(assets[2], (await Query(q => q.GetPreviousBeforeAsync(viewer, assets[3])))!.AssetId);
        Assert.Equal(_episodes[2].Id.Value, (await Query(q => q.GetPreviousBeforeAsync(viewer, assets[3])))!.UnitId);
        Assert.Null(await Query(q => q.GetPreviousBeforeAsync(viewer, assets[0]))); // the first numbered one
        Assert.Equal(special1, (await Query(q => q.GetPreviousBeforeAsync(viewer, special2)))!.AssetId);
        Assert.Null(await Query(q => q.GetPreviousBeforeAsync(viewer, special1)));
    }

    [Fact]
    public async Task Previous_before_a_multi_episode_file_is_the_episode_before_its_first()
    {
        var viewer = Member();
        var first = await EpisodeAsync(0);
        var pair = await RegisterAsync(_workId.Value, [_episodes[1].Id.Value, _episodes[2].Id.Value], "pair");

        Assert.Equal(first, (await Query(q => q.GetPreviousBeforeAsync(viewer, pair)))!.AssetId);
    }

    [Fact]
    public async Task Next_after_is_null_for_a_film_and_for_a_series_the_viewer_may_not_see()
    {
        var viewer = Member();
        Guid movieWork;
        await using (var scope = _provider.CreateAsyncScope())
        {
            movieWork = (await scope.ServiceProvider.GetRequiredService<ICatalogCommands>()
                .AddMovieAsync("A Film", 2020, [new ExternalId(MetadataProvider.Tmdb, "77")])).Value.Value;
        }

        var film = await RegisterAsync(movieWork, [movieWork], "film");
        var episode = await EpisodeAsync(0);
        await EpisodeAsync(1);
        Assert.Null(await Query(q => q.GetNextAfterAsync(viewer, film)));
        Assert.NotNull(await Query(q => q.GetNextAfterAsync(viewer, episode)));

        await using (var scope = _provider.CreateAsyncScope())
        {
            var collections = scope.ServiceProvider.GetRequiredService<ICollectionAdministration>();
            var shelf = await collections.CreateAsync("Late", CollectionKind.Series, CollectionAccessMode.Restricted);
            await collections.MoveWorkAsync(_workId, shelf.Value);
        }

        Assert.Null(await Query(q => q.GetNextAfterAsync(viewer, episode)));
    }

    // -- continue watching and history -----------------------------------------------------------

    [Fact]
    public async Task Continue_watching_names_the_episode_and_carries_a_finished_one_to_its_next()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[0], 960);

        var tiles = await Query(q => q.GetContinueWatchingAsync(viewer, 10));

        var tile = Assert.Single(tiles);
        Assert.True(tile.IsNextUp);
        Assert.Equal((1, 2), (tile.SeasonNumber, tile.EpisodeNumber));
        Assert.Equal("Two", tile.EpisodeTitle);
        Assert.Equal(0, tile.PositionTicks);
        Assert.Equal("Series", tile.Work.Kind);
        Assert.False(string.IsNullOrEmpty(tile.Work.Title));

        await WatchAsync(viewer, assets[1], 300);
        tile = Assert.Single(await Query(q => q.GetContinueWatchingAsync(viewer, 10)));
        Assert.False(tile.IsNextUp);
        Assert.Equal(300, tile.PositionTicks);
    }

    [Fact]
    public async Task Continue_watching_lists_films_once_and_not_finished_ones()
    {
        var viewer = Member();
        var unfinished = await FilmAsync("Half", 1);
        var finished = await FilmAsync("Done", 2);
        await WatchAsync(viewer, unfinished, 500);
        await WatchAsync(viewer, finished, 960);

        var tiles = await Query(q => q.GetContinueWatchingAsync(viewer, 10));

        var tile = Assert.Single(tiles);
        Assert.Equal(unfinished, tile.AssetId);
        Assert.Null(tile.SeasonNumber);
        Assert.Equal(("Movie", "Half"), (tile.Work.Kind, tile.Work.Title));
    }

    [Fact]
    public async Task Continue_watching_reads_a_bounded_number_of_series_however_many_there_are()
    {
        var viewer = Member();
        for (var i = 0; i < 30; i++)
        {
            await using var scope = _provider.CreateAsyncScope();
            var work = (await scope.ServiceProvider.GetRequiredService<ICatalogCommands>()
                .AddSeriesAsync($"Show {i}", 2000 + i, [new ExternalId(MetadataProvider.Tvdb, $"9{i}")])).Value;
            await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().SyncSeriesStructureAsync(work.Value, new SeriesStructure(
                Uuid7.New(), "tvdb", [new SeasonStructureInput(1)], [new EpisodeStructureInput(1, 1, "A"), new EpisodeStructureInput(1, 2, "B")]));
            var episodes = await scope.ServiceProvider.GetRequiredService<ICatalogSeriesQuery>().GetAllEpisodesAsync(work);
            var asset = await RegisterAsync(work.Value, [episodes[0].Id.Value], $"s{i}");
            await WatchAsync(viewer, asset, 400);
        }

        var tiles = await Query(q => q.GetContinueWatchingAsync(viewer, 1000));

        Assert.Equal(PlaybackQuery.MaxContinue, tiles.Count);
    }

    [Fact]
    public async Task History_lists_newest_first_in_pages_and_remove_forgets_a_title()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        foreach (var asset in assets.Take(4))
        {
            await WatchAsync(viewer, asset, 960);
            await Task.Delay(5);
        }

        var first = await Query(q => q.GetHistoryAsync(viewer, 3, null));
        var second = await Query(q => q.GetHistoryAsync(viewer, 3, first.NextCursor));

        Assert.Equal([assets[3], assets[2], assets[1]], first.Entries.Select(e => e.AssetId));
        Assert.NotNull(first.NextCursor);
        Assert.Equal([assets[0]], second.Entries.Select(e => e.AssetId));
        Assert.Null(second.NextCursor);
        Assert.Equal((2, 1), (first.Entries[0].SeasonNumber, first.Entries[0].EpisodeNumber));

        await using (var scope = _provider.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>();
            await commands.RemoveFromHistoryAsync(viewer.UserId, [assets[3]]);
            await commands.RemoveFromHistoryAsync(viewer.UserId, [assets[3]]); // again: nothing to say
        }

        var after = await Query(q => q.GetHistoryAsync(viewer, 10, null));
        Assert.DoesNotContain(after.Entries, e => e.AssetId == assets[3]);
        Assert.Equal(3, after.Entries.Count);
        Assert.Null(await ProgressAsync(viewer, assets[3]));
    }

    [Fact]
    public async Task History_is_the_viewers_own_and_leaves_out_titles_they_may_not_see()
    {
        var viewer = Member();
        var other = Member();
        var asset = await EpisodeAsync(0);
        await WatchAsync(viewer, asset, 960);
        await WatchAsync(other, asset, 960);
        Assert.Single((await Query(q => q.GetHistoryAsync(viewer, 10, null))).Entries);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var collections = scope.ServiceProvider.GetRequiredService<ICollectionAdministration>();
            var shelf = await collections.CreateAsync("Away", CollectionKind.Series, CollectionAccessMode.Restricted);
            await collections.MoveWorkAsync(_workId, shelf.Value);
        }

        Assert.Empty((await Query(q => q.GetHistoryAsync(viewer, 10, null))).Entries);
        Assert.Empty((await Query(q => q.GetHistoryAsync(viewer, 10, "garbage"))).Entries);
    }

    [Fact]
    public async Task Watch_states_answer_a_page_of_works_in_one_read()
    {
        var viewer = Member();
        var done = await FilmAsync("Seen", 10);
        var half = await FilmAsync("Partly", 11);
        var untouched = await FilmAsync("Fresh", 12);
        await WatchAsync(viewer, done, 960);
        await WatchAsync(viewer, half, 400);
        var works = new List<Guid>();
        foreach (var asset in new[] { done, half, untouched })
        {
            works.Add((await Query(q => q.GetProgressAsync(new Viewer(viewer.UserId, IsAdministrator: true), asset)))?.WorkId ?? Guid.Empty);
        }

        var states = await Query(q => q.GetWatchStatesAsync(viewer, [.. works.Where(w => w != Guid.Empty)]));

        Assert.Equal(2, states.Count);
        Assert.True(states.Single(s => s.AssetId == done).Played);
        Assert.True(states.Single(s => s.AssetId == half).Resumable);
    }

    // -- tracks and settings ---------------------------------------------------------------------

    [Fact]
    public async Task Subtitles_turned_off_are_remembered_as_a_choice_and_not_as_never_chosen()
    {
        var viewer = Member();
        // Spanish film with a flagged default English subtitle track.
        var asset = await EpisodeAsync(0, audio: ["spa"], subtitles: [("eng", false, true)]);
        var first = await OpenAsync(viewer, asset);
        Assert.Equal(2, first.Selection.SubtitleStreamIndex); // the file's own default

        await ChooseSubtitleAsync(viewer, first, null);
        var second = await OpenAsync(viewer, asset);

        Assert.Null(second.Selection.SubtitleStreamIndex);
    }

    [Fact]
    public async Task A_choice_on_one_episode_travels_to_the_next_by_language()
    {
        var viewer = Member();
        var one = await EpisodeAsync(0, audio: ["eng", "jpn"], subtitles: [("eng", false, false), ("spa", false, false)]);
        // The next episode's file lists its tracks in another order.
        var two = await EpisodeAsync(1, audio: ["jpn", "eng"], subtitles: [("spa", false, false), ("eng", false, false)]);

        var ticket = await OpenAsync(viewer, one, new PlaybackPreferences(AudioStreamIndex: 2, SubtitleStreamIndex: 4));
        Assert.Equal((2, 4), (ticket.Selection.AudioStreamIndex, ticket.Selection.SubtitleStreamIndex));

        var next = await OpenAsync(viewer, two);

        // jpn audio is stream 1 here, and Spanish subtitles are stream 3 (the first of the two subtitles).
        Assert.Equal(1, next.Selection.AudioStreamIndex);
        Assert.Equal(3, next.Selection.SubtitleStreamIndex);
    }

    [Fact]
    public async Task Subtitles_off_on_one_episode_stay_off_on_the_next()
    {
        var viewer = Member();
        var one = await EpisodeAsync(0, audio: ["eng"], subtitles: [("eng", false, true)]);
        var two = await EpisodeAsync(1, audio: ["eng"], subtitles: [("eng", false, true)]);
        var ticket = await OpenAsync(viewer, one);
        await ChooseSubtitleAsync(viewer, ticket, null);

        var next = await OpenAsync(viewer, two);

        Assert.Null(next.Selection.SubtitleStreamIndex);
    }

    [Fact]
    public async Task The_viewers_defaults_apply_after_what_they_chose_and_before_the_file()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0, audio: ["eng", "fre"], subtitles: [("eng", false, false), ("fre", false, false), ("eng", true, false)]);
        Assert.Equal(1, (await OpenAsync(viewer, asset)).Selection.AudioStreamIndex); // file default, no settings

        await SaveSettingsAsync(viewer, new PlaybackSettingsView("fr", SubtitleMode.Always, "en", AutoplayNext: false));
        var other = await EpisodeAsync(1, audio: ["eng", "fre"], subtitles: [("eng", false, false), ("fre", false, false), ("eng", true, false)]);
        var ticket = await OpenAsync(viewer, other);

        Assert.Equal(2, ticket.Selection.AudioStreamIndex); // French
        Assert.Equal(3, ticket.Selection.SubtitleStreamIndex); // English, the full one
        var settings = await Query(q => q.GetSettingsAsync(viewer.UserId));
        Assert.False(settings.AutoplayNext);
        Assert.True(settings.Saved);

        await SaveSettingsAsync(viewer, new PlaybackSettingsView(null, SubtitleMode.Off, null, true));
        var third = await EpisodeAsync(2, audio: ["eng"], subtitles: [("eng", false, true)]);
        Assert.Null((await OpenAsync(viewer, third)).Selection.SubtitleStreamIndex);

        await SaveSettingsAsync(viewer, new PlaybackSettingsView(null, SubtitleMode.Forced, null, true));
        var fourth = await EpisodeAsync(3, audio: ["eng"], subtitles: [("eng", false, true), ("eng", true, false)]);
        Assert.Equal(3, (await OpenAsync(viewer, fourth)).Selection.SubtitleStreamIndex); // the forced one
    }

    [Fact]
    public async Task Settings_default_until_saved_and_refuse_what_is_not_a_language()
    {
        var viewer = Member();
        var before = await Query(q => q.GetSettingsAsync(viewer.UserId));
        Assert.False(before.Saved);
        Assert.True(before.AutoplayNext);

        var bad = await SaveSettingsAsync(viewer, new PlaybackSettingsView("../etc", SubtitleMode.Off, null, true), expectSuccess: false);
        Assert.Equal(PlaybackErrors.InvalidSetting, bad.Error.Code);
        Assert.False((await Query(q => q.GetSettingsAsync(viewer.UserId))).Saved);
    }

    [Fact]
    public async Task One_viewers_settings_never_reach_another()
    {
        var viewer = Member();
        var other = Member();
        await SaveSettingsAsync(viewer, new PlaybackSettingsView("fr", SubtitleMode.Always, "fr", false));

        Assert.False((await Query(q => q.GetSettingsAsync(other.UserId))).Saved);
    }

    [Fact]
    public async Task A_remembered_stream_index_from_before_still_applies()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0, audio: ["eng", "fre"], subtitles: []);
        // A row as an older version wrote it: an audio index, no flags.
        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlaybackDbContext>();
            var row = PlaybackProgress.Create(viewer.UserId, asset, DateTimeOffset.UtcNow);
            row.Record(400, Duration, audioStreamIndex: 2, subtitleStreamIndex: null, DateTimeOffset.UtcNow);
            db.Progress.Add(row);
            await db.SaveChangesAsync();
        }

        Assert.Equal(2, (await OpenAsync(viewer, asset)).Selection.AudioStreamIndex);
    }

    [Fact]
    public async Task A_reopen_that_carries_the_current_tracks_over_remembers_nothing()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0, audio: ["eng", "fre"], subtitles: []);
        await OpenAsync(viewer, asset);

        // A reconnect, a quality change or a far seek: what plays now goes along, but nobody picked it.
        await OpenAsync(viewer, asset, new PlaybackPreferences(
            AudioStreamIndex: 1, SubtitlesOff: true, StartPositionTicks: 400, KeepAudio: true, KeepSubtitles: true));

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlaybackDbContext>();
        Assert.False(await db.WorkChoices.AnyAsync(c => c.UserId == viewer.UserId));
        Assert.False(await db.Progress.AnyAsync(p => p.UserId == viewer.UserId && p.SubtitleChoiceMade));
    }

    [Fact]
    public async Task A_reopen_keeps_what_was_carried_over_apart_from_the_one_thing_the_viewer_picked()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0, audio: ["eng", "fre"], subtitles: []);

        await OpenAsync(viewer, asset, new PlaybackPreferences(
            AudioStreamIndex: 2, SubtitlesOff: true, KeepAudio: false, KeepSubtitles: true));

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlaybackDbContext>();
        var choice = await db.WorkChoices.SingleAsync(c => c.UserId == viewer.UserId);
        Assert.Equal("fr", choice.AudioLanguage);
        Assert.Null(choice.SubtitlesOn); // the "off" that came along is not a choice
        Assert.False(await db.Progress.AnyAsync(p => p.UserId == viewer.UserId && p.SubtitleChoiceMade));
    }

    [Fact]
    public async Task Marking_an_unstarted_title_unwatched_answers_with_a_neutral_state_every_time()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);

        var first = await SetPlayedAsync(viewer, [asset], false);
        var second = await SetPlayedAsync(viewer, [asset], false);

        foreach (var view in new[] { first.Single(), second.Single() })
        {
            Assert.Equal(asset, view.AssetId);
            Assert.False(view.Played);
            Assert.Equal(0, view.PositionTicks);
        }

        Assert.Null(await ProgressAsync(viewer, asset)); // nothing was written for it
        Assert.Empty(await SetPlayedAsync(viewer, [Uuid7.New()], false)); // a missing file is still not found
    }

    [Fact]
    public async Task Two_first_marks_of_the_same_title_at_once_both_succeed_and_count_once()
    {
        var viewer = Member();
        var asset = await EpisodeAsync(0);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SetPlayedAsync(viewer, [asset], true)));

        Assert.All(results, r => Assert.True(r.Single().Played));
        Assert.Equal(1, (await ProgressAsync(viewer, asset))!.PlayCount);
    }

    [Fact]
    public async Task A_half_watched_special_appears_in_continue_watching()
    {
        var viewer = Member();
        var special = await RegisterAsync(_workId.Value, [_specials[0].Id.Value], $"special-{_pathCounter++}");
        await WatchAsync(viewer, special, 400);

        var tile = Assert.Single(await Query(q => q.GetContinueWatchingAsync(viewer, 10)));

        Assert.Equal(special, tile.AssetId);
        Assert.False(tile.IsNextUp);
        Assert.Equal(400, tile.PositionTicks);
        Assert.Equal(0, tile.SeasonNumber);
    }

    [Fact]
    public async Task A_special_does_not_hide_the_numbered_episode_the_viewer_was_in_more_recently()
    {
        var viewer = Member();
        var special = await RegisterAsync(_workId.Value, [_specials[0].Id.Value], $"special-{_pathCounter++}");
        var episode = await EpisodeAsync(0);
        await WatchAsync(viewer, special, 400);
        await WatchAsync(viewer, episode, 300);

        var tile = Assert.Single(await Query(q => q.GetContinueWatchingAsync(viewer, 10)));

        Assert.Equal(episode, tile.AssetId);
    }

    [Fact]
    public async Task An_older_unfinished_episode_comes_before_the_next_one_after_a_later_finished_episode()
    {
        var viewer = Member();
        var assets = await AllEpisodesAsync();
        await WatchAsync(viewer, assets[1], 400); // left at 40 %
        await WatchAsync(viewer, assets[3], 960); // then a later one finished

        var tile = Assert.Single(await Query(q => q.GetContinueWatchingAsync(viewer, 10)));

        Assert.Equal(assets[1], tile.AssetId);
        Assert.False(tile.IsNextUp);
        Assert.Equal(400, tile.PositionTicks);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private static Viewer Member() => new(Uuid7.New(), IsAdministrator: false);

    private static readonly ClientCapability Capability = new(["matroska"], ["h264"], ["aac"], MaxHeight: null);

    private async Task<List<Guid>> AllEpisodesAsync()
    {
        var assets = new List<Guid>();
        for (var i = 0; i < _episodes.Count; i++)
        {
            assets.Add(await EpisodeAsync(i));
        }

        return assets;
    }

    private async Task<Guid> EpisodeAsync(
        int index,
        string[]? audio = null,
        (string Language, bool Forced, bool Default)[]? subtitles = null,
        string? path = null) =>
        await RegisterAsync(_workId.Value, [_episodes[index].Id.Value], $"ep{index}-{_pathCounter++}", audio, subtitles, path);

    private async Task<Guid> FilmAsync(string title, int number)
    {
        await using var scope = _provider.CreateAsyncScope();
        var work = (await scope.ServiceProvider.GetRequiredService<ICatalogCommands>()
            .AddMovieAsync(title, 2000 + number, [new ExternalId(MetadataProvider.Tmdb, $"5{number}")])).Value.Value;
        return await RegisterAsync(work, [work], $"film{number}");
    }

    private async Task<Guid> RegisterAsync(
        Guid workId,
        IReadOnlyList<Guid> unitIds,
        string name,
        string[]? audio = null,
        (string Language, bool Forced, bool Default)[]? subtitles = null,
        string? path = null)
    {
        var assetId = Uuid7.New();
        var streams = new List<MediaStreamInput> { new(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false) };
        var index = 1;
        foreach (var (language, position) in (audio ?? ["eng"]).Select((l, i) => (l, i)))
        {
            streams.Add(new MediaStreamInput(index++, MediaStreamType.Audio, "aac", language, 2, null, null, null, null, position == 0, false));
        }

        foreach (var (language, forced, isDefault) in subtitles ?? [])
        {
            streams.Add(new MediaStreamInput(index++, MediaStreamType.Subtitle, "subrip", language, null, null, null, null, null, isDefault, forced));
        }

        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId, workId, TargetIds: [Uuid7.New()], FullPath: path ?? $"/data/library/{name}.mkv", Size: 2_000_000_000,
            Container: "matroska", Streams: streams, UnitIds: unitIds));
        return assetId;
    }

    private async Task<PlaybackTicket> OpenAsync(Viewer viewer, Guid assetId, PlaybackPreferences? preferences = null)
    {
        var result = await RequestAsync(viewer, assetId, preferences);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        return result.Value;
    }

    private async Task<Cinomni.Kernel.Results.Result<PlaybackTicket>> RequestAsync(
        Viewer viewer, Guid assetId, PlaybackPreferences? preferences = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>()
            .RequestPlaybackAsync(viewer, assetId, Capability, preferences);
    }

    private async Task ReportAsync(Viewer viewer, PlaybackTicket ticket, long position, long? sequence = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().ReportProgressAsync(
            viewer, ticket.SessionId, position, Duration, isPaused: false, sequence: sequence);
    }

    private async Task StopAsync(Viewer viewer, PlaybackTicket ticket)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().StopPlaybackAsync(viewer.UserId, ticket.SessionId);
    }

    /// <summary>Opens a session on the file and reports one position, as a player does.</summary>
    private async Task WatchAsync(Viewer viewer, Guid assetId, long position)
    {
        var ticket = await OpenAsync(viewer, assetId);
        await ReportAsync(viewer, ticket, position);
        await Task.Delay(2); // distinct update times, so "most recent" is not a tie
    }

    private async Task ChooseSubtitleAsync(Viewer viewer, PlaybackTicket ticket, int? index)
    {
        await using var scope = _provider.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>()
            .ChooseSubtitleAsync(viewer, ticket.SessionId, index));
    }

    private async Task<IReadOnlyList<PlaybackProgressView>> SetPlayedAsync(Viewer viewer, IReadOnlyList<Guid> assets, bool played)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().SetPlayedAsync(viewer, assets, played);
    }

    private async Task<Cinomni.Kernel.Results.Result> SaveSettingsAsync(
        Viewer viewer, PlaybackSettingsView settings, bool expectSuccess = true)
    {
        await using var scope = _provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().SaveSettingsAsync(viewer.UserId, settings);
        Assert.Equal(expectSuccess, result.IsSuccess);
        return result;
    }

    private Task<PlaybackProgressView?> ProgressAsync(Viewer viewer, Guid assetId) =>
        Query(q => q.GetProgressAsync(new Viewer(viewer.UserId, IsAdministrator: true), assetId));

    private async Task<T> Query<T>(Func<IPlaybackQuery, Task<T>> query)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<IPlaybackQuery>());
    }
}
