using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A name in the library says what a file was taken for when it arrived, not what it is. Once an
/// administrator says that the file under the name of one episode is another one, the next download of the
/// first lands on a name that something else is played from.
/// </summary>
public sealed class OccupiedPathTests : IAsyncLifetime
{
    private const string First = "Northern Line (2010)/Season 01/Northern Line - S01E01 - Part 1.mkv";
    private const string FirstAndSecond = "Northern Line (2010)/Season 01/Northern Line - S01E01-E02 - Part 1.mkv";
    private const string CopperRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Copper = $"{CopperRelease}/{CopperRelease}.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _line;
    private Guid[] _parts = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_occupied");
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [6]);
        _lab.Shows.Add("202", "Harbour Watch", 2014, seasons: [2]);
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _line = await _lab.AddShowAsync("Northern Line", 2010, "201");
        _parts = [.. (await _lab.EpisodesAsync(_line)).Select(episode => episode.Id)];
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Theory]
    [InlineData("Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv")]
    [InlineData("[Group] Northern Line - 01 (1080p).mkv")]
    [InlineData("Northern.Line.2010.01.08.1080p.WEB.x264-GRP.mkv")]
    public async Task An_episode_lands_beside_the_file_that_plays_another_one_under_its_name(string release)
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 2);
        var before = await File.ReadAllTextAsync(_lab.Managed.PathOf(First));

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], release);

        Assert.Equal(First, await _lab.PlayedForAsync(_parts[1]));
        Assert.Equal(before, await File.ReadAllTextAsync(_lab.Managed.PathOf(First)));
        var beside = await _lab.PlayedForAsync(_parts[0]);
        Assert.NotNull(beside);
        Assert.NotEqual(First, beside);
        AssertNothingWasSetAside();
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        // The next one of the same episode replaces its own, under the name it already has.
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.2160p.WEB.x265-NEW.mkv");
        Assert.Equal((beside, First), (await _lab.PlayedForAsync(_parts[0]), await _lab.PlayedForAsync(_parts[1])));
        Assert.EndsWith(Path.GetFileName(beside), Assert.Single(_lab.SetAside()), StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllTextAsync(_lab.Managed.PathOf(First)));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task A_season_lands_around_a_file_that_plays_another_episode()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 6);

        await _lab.FinishEpisodesAsync(
            _line,
            [_parts[0], _parts[1], _parts[2]],
            "Northern.Line.S01.1080p.BluRay.x264-GRP",
            "Northern.Line.S01E01.1080p.mkv", "Northern.Line.S01E02.1080p.mkv", "Northern.Line.S01E03.1080p.mkv");

        Assert.Equal(First, await _lab.PlayedForAsync(_parts[5]));
        foreach (var part in _parts[..3])
        {
            Assert.NotNull(await _lab.PlayedForAsync(part));
        }

        AssertNothingWasSetAside();
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task A_file_of_two_episodes_does_not_set_aside_one_that_also_holds_a_third()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0], _parts[1]], "Northern.Line.S01E01E02.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(FirstAndSecond, 1, 3);

        await _lab.FinishEpisodesAsync(_line, [_parts[0], _parts[1]], "Northern.Line.S01E01E02.1080p.BluRay.x264-GRP.mkv");

        Assert.True(File.Exists(_lab.Managed.PathOf(FirstAndSecond)));
        AssertNothingWasSetAside();
        Assert.NotEqual(FirstAndSecond, await _lab.PlayedForAsync(_parts[0]));
        Assert.Equal(await _lab.PlayedForAsync(_parts[0]), await _lab.PlayedForAsync(_parts[1]));
    }

    [Fact]
    public async Task A_file_that_is_missing_keeps_its_name_for_when_it_is_back()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 2);
        File.Move(_lab.Managed.PathOf(First), _lab.PathOf("elsewhere"));
        await ScanAsync();
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");
        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        Assert.False(File.Exists(_lab.Managed.PathOf(First)));
        File.Move(_lab.PathOf("elsewhere"), _lab.Managed.PathOf(First));
        await ScanAsync();
        Assert.Equal(First, await _lab.PlayedForAsync(_parts[1]));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task An_import_cut_short_after_it_landed_finds_its_file_again()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 2);
        const string Release = "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv";
        var beside = $"Northern Line (2010) [{_line.ToString("N")[^8..]}]/Season 01/Northern Line - S01E01 - Part 1.mkv";
        var staged = new MediaTree(_lab.PathOf("staging")).Video(Release);
        await _lab.WithAsync<ImportDbContext>(async database =>
        {
            database.Jobs.Add(ImportJob.Create(
                Uuid7.New(), Uuid7.New(), Uuid7.New(), _line, _parts[0], staged, _lab.Clock.GetUtcNow(), [_parts[0]]));
            await database.SaveChangesAsync();
        });
        await _lab.WriteDownAsync(staged, FileOperationType.Copy, staged, _lab.Managed.PathOf(beside));
        Directory.CreateDirectory(Path.GetDirectoryName(_lab.Managed.PathOf(beside))!);
        File.Copy(staged, _lab.Managed.PathOf(beside));

        await _lab.RestartAsync();
        await _lab.SettleAsync();

        Assert.Equal((beside, First), (await _lab.PlayedForAsync(_parts[0]), await _lab.PlayedForAsync(_parts[1])));
        AssertNothingWasSetAside();
        Assert.Equal(2, Directory.EnumerateFiles(_lab.Managed.Root, "*.mkv", SearchOption.AllDirectories).Count());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task A_file_corrected_while_its_replacement_is_being_read_is_left_alone()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await ScanAsync();
        var file = (await _lab.FileAsync(First)).Id;
        _lab.Probe.OnProbe = path =>
        {
            if (path.Contains("GRP", StringComparison.Ordinal))
            {
                _lab.Probe.OnProbe = null;
                Task.Run(() => _lab.WithAsync<LibraryFileActions>(async actions => Assert.True((await actions.AssignAsync(
                    [file], new LibraryAssignment(LibraryFileKind.Series, WorkId: _line, Season: 1, Episodes: [2]))).IsSuccess)))
                    .GetAwaiter().GetResult();
            }
        };

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");
        await _lab.SettleAsync();

        Assert.Equal((null, First), (await _lab.PlayedForAsync(_parts[0]), await _lab.PlayedForAsync(_parts[1])));
        AssertNothingWasSetAside();

        // It says so, waits, and lands beside it with the next try.
        _lab.Clock.Advance(TimeSpan.FromHours(1));
        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(new RedriveDueImportsCommand(), idempotencyKey: "test:redrive"));
        await _lab.SettleAsync();
        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        Assert.Equal(First, await _lab.PlayedForAsync(_parts[1]));
        AssertNothingWasSetAside();
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_only_file_with_an_episode_is_never_set_aside_for_one_of_its_name(int scans)
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 1, 2);
        var before = await File.ReadAllTextAsync(_lab.Managed.PathOf(First));
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");
        await ScanAsync(scans);

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.2160p.WEB.x265-NEW.mkv");

        Assert.Equal(before, await File.ReadAllTextAsync(_lab.Managed.PathOf(First)));
        var played = await _lab.PlayedForAsync(_parts[0]);
        Assert.NotNull(played);
        Assert.NotEqual(First, played);
        // The second one of the first episode replaced its own, and nothing else moved.
        Assert.EndsWith(Path.GetFileName(played), Assert.Single(_lab.SetAside()), StringComparison.Ordinal);
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_file_replaced_in_part_keeps_its_name_from_the_episode_it_is_named_after(int scans)
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 2, 3);
        var before = await File.ReadAllTextAsync(_lab.Managed.PathOf(First));
        await _lab.FinishEpisodesAsync(_line, [_parts[1]], "Northern.Line.S01E02.1080p.BluRay.x264-GRP.mkv");
        await ScanAsync(scans);

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");

        Assert.Equal(before, await File.ReadAllTextAsync(_lab.Managed.PathOf(First)));
        Assert.NotNull(await _lab.PlayedForAsync(_parts[0]));
        Assert.NotNull(await _lab.PlayedForAsync(_parts[1]));
        AssertNothingWasSetAside();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_somebody_left_out_or_said_is_another_episode_is_not_set_aside(bool isLeftOut)
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[1]], "Northern.Line.S01E02.1080p.BluRay.x264-GRP.mkv");
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await ScanAsync();
        await _lab.ActAsync(
            (actions, ids) => isLeftOut
                ? actions.IgnoreAsync(ids)
                : actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Series, WorkId: _line, Season: 1, Episodes: [2])),
            First);
        var before = await File.ReadAllTextAsync(_lab.Managed.PathOf(First));

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.BluRay.x264-GRP.mkv");

        Assert.Equal(before, await File.ReadAllTextAsync(_lab.Managed.PathOf(First)));
        var played = await _lab.PlayedForAsync(_parts[0]);
        Assert.NotNull(played);
        Assert.NotEqual(First, played);
        AssertNothingWasSetAside();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task With_both_names_taken_the_next_one_is_used()
    {
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.720p.WEB.x264-OLD.mkv");
        await CorrectAsync(First, 2);
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.1080p.WEB.x264-ANY.mkv");
        var second = (await _lab.PlayedForAsync(_parts[0]))!;
        await CorrectAsync(second, 3);

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.2160p.WEB.x265-NEW.mkv");

        var third = await _lab.PlayedForAsync(_parts[0]);
        Assert.Equal($"Northern Line (2010) [{_line.ToString("N")[^8..]}-2]/Season 01/Northern Line - S01E01 - Part 1.mkv", third);
        Assert.Equal((First, second), (await _lab.PlayedForAsync(_parts[1]), await _lab.PlayedForAsync(_parts[2])));
        AssertNothingWasSetAside();

        // And the one after that replaces it there.
        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.2160p.BluRay.x265-END.mkv");
        Assert.Equal(third, await _lab.PlayedForAsync(_parts[0]));
        Assert.Single(_lab.SetAside());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task With_every_name_taken_the_import_is_refused_and_says_why()
    {
        var tag = _line.ToString("N")[^8..];
        string[] tags = ["", $" [{tag}]", .. Enumerable.Range(2, 8).Select(number => $" [{tag}-{number}]")];
        foreach (var name in tags)
        {
            _lab.Managed.Video($"Northern Line (2010){name}/Season 01/Northern Line - S01E01 - Part 1.mkv", content: $"theirs{name}");
        }

        await ScanAsync();
        var before = _lab.Managed.Inventory();

        await _lab.FinishEpisodesAsync(_line, [_parts[0]], "Northern.Line.S01E01.2160p.WEB.x265-NEW.mkv");

        Assert.Equal(before, _lab.Managed.Inventory());
        var refused = await _lab.WithAsync<ImportDbContext, ImportFileMatch>(database =>
            database.Matches.AsNoTracking().Where(match => match.SourcePath.Contains("NEW")).SingleAsync());
        Assert.Equal(
            (ImportFileMatchState.Failed, ImportReasons.Rejected, "a file that Cinomni did not put there already has its library path"),
            (refused.State, refused.ReasonCode, refused.Reason));
    }

    [Fact]
    public async Task A_film_lands_beside_a_file_that_is_being_corrected_to_something_else()
    {
        var copper = await _lab.AddFilmAsync("Copper Sky", 2011, "103");
        await _lab.FinishDownloadAsync(copper, $"{CopperRelease}.mkv", height: 720);
        await ScanAsync();
        // The provider gives no episodes yet: the correction waits for them, and nothing plays the file.
        _lab.Shows.RecordsAreDown = true;
        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, Provider: "tvdb", ExternalId: "202", Season: 1, Episodes: [1])),
            Copper);
        Assert.Equal(LibraryFileState.Adopting, (await _lab.FileAsync(Copper)).State);

        await _lab.FinishDownloadAsync(copper, $"again/{CopperRelease}.mkv");

        AssertNothingWasSetAside();
        Assert.NotNull(await _lab.PlayedForAsync(copper));
        Assert.NotEqual(Copper, await _lab.PlayedForAsync(copper));

        _lab.Shows.RecordsAreDown = false;
        _lab.Clock.Advance(TimeSpan.FromHours(3));
        await _lab.SettleAsync();
        var harbour = (await _lab.WorksAsync()).Single(work => work.Title == "Harbour Watch");
        Assert.Equal(Copper, await _lab.PlayedForAsync((await _lab.EpisodesAsync(harbour.Id))[0].Id));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    /// <summary>Says that a file of Cinomni's own library holds other episodes than its name says.</summary>
    private async Task CorrectAsync(string path, params int[] episodes)
    {
        await ScanAsync();
        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, WorkId: _line, Season: 1, Episodes: episodes)),
            path);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync(path)).State);
    }

    private async Task ScanAsync(int times = 1)
    {
        for (var time = 0; time < times; time++)
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(_managed)).State);
        }
    }

    private void AssertNothingWasSetAside() => Assert.Empty(_lab.SetAside());
}
