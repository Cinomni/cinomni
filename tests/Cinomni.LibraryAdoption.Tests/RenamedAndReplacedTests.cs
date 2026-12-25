using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The household renames what Cinomni imported, moves the library or puts files of its own in it, and better
/// versions go on arriving. What is played is still the best of them, what it replaced still goes to the
/// recycle folder, and what somebody took out of there still stays.
/// </summary>
public sealed class RenamedAndReplacedTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string BestRelease = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";
    private const string Renamed = $"{OldRelease}/My copy of Copper Sky 2011.mkv";
    private const string Folder = "Northern Line (2010)";
    private const string First = $"{Folder}/Season 01/Northern Line - S01E01 - Part 1.mkv";
    private const string Both = $"{Folder}/Season 01/Northern Line - S01E01-E02 - Part 1.mkv";
    private const string Second = $"{Folder}/Season 01/Northern Line - S01E02 - Part 2.mkv";

    private LibraryLab _lab = null!;
    private MediaTree _library = null!;
    private Guid _managed;
    private Guid _film;
    private Guid _show;
    private Guid[] _episodes = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_renamed");
        _library = _lab.Managed;
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        _show = await _lab.AddShowAsync("Northern Line", 2010, "201");
        _episodes = [.. (await _lab.EpisodesAsync(_show)).Select(episode => episode.Id)];
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task Episodes_in_a_folder_the_household_renamed_are_set_aside_for_better_ones()
    {
        await ImportSeasonAsync("720p.WEB.x264-OLD");
        await ScanAsync();
        Directory.Move(_library.PathOf(Folder), _library.PathOf("Northern Line"));
        await ScanAsync();

        await ImportSeasonAsync("1080p.BluRay.x264-GRP");

        Assert.Equal([First, Second], Videos());
        Assert.Equal(2, _lab.SetAside().Count);
        await _lab.RemoveWorkAsync(_show, deleteFiles: true);
        Assert.Empty(Videos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replaced_episode_put_back_under_another_name_is_the_households(bool isScannedBefore)
    {
        const string Kept = "Kept/Northern Line - S01E01.mkv";
        await ImportEpisodeAsync("720p.WEB.x264-OLD");
        await ScanAsync();
        await ImportEpisodeAsync("1080p.BluRay.x264-GRP");
        if (isScannedBefore)
        {
            await ScanAsync();
        }

        PutBackAs(Kept);
        await ScanAsync();
        await ImportEpisodeAsync("2160p.BluRay.x265-NEW");
        await ScanAsync();
        await _lab.RemoveWorkAsync(_show, deleteFiles: true);

        Assert.Equal([Kept], Videos());
    }

    [Theory]
    [InlineData("Kept/Northern Line - S01E01.mkv", false)]
    [InlineData("Northern Line/Season 01/Northern Line - S01E01 - Part 1.mkv", false)]
    [InlineData("Northern Line/Season 01/Northern Line - S01E01 - Part 1.mkv", true)]
    public async Task What_came_out_of_the_recycle_folder_stays_also_when_its_folder_had_been_renamed(string kept, bool isLibraryMoved)
    {
        await ImportEpisodeAsync("720p.WEB.x264-OLD");
        await ScanAsync();
        Directory.Move(_library.PathOf(Folder), _library.PathOf("Northern Line"));
        await ScanAsync();
        await ImportEpisodeAsync("1080p.BluRay.x264-GRP");
        PutBackAs(kept);
        await ScanAsync();
        if (isLibraryMoved)
        {
            await MoveTheLibraryAsync("another disk");
            await ScanAsync();
        }

        await _lab.RemoveWorkAsync(_show, deleteFiles: true);

        Assert.Equal([kept], Videos());
    }

    [Fact]
    public async Task A_file_of_the_household_stays_theirs_when_the_same_release_is_imported()
    {
        var staged = new MediaTree(_lab.PathOf("staging")).Video($"{NewRelease}.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(_library.PathOf(New))!);
        File.Copy(staged, _library.PathOf(New));
        await ScanAsync();
        Assert.Equal(LibraryFileOrigin.Adopted, (await _lab.FileAsync(New)).Origin);

        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new ProcessCompletedDownloadCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), _film, _film, staged, [_film]), "same"));
        await _lab.SettleAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await ImportFilmAsync(BestRelease, height: 2160);
        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.Equal([New], Videos());
        Assert.DoesNotContain(_lab.SetAside(), file => file.EndsWith($"{NewRelease}.mkv", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_content_put_back_by_the_household_is_theirs()
    {
        await ImportFilmAsync(NewRelease);
        await ScanAsync();
        var copy = _lab.PathOf("a copy of their own.mkv");
        File.Copy(_library.PathOf(New), copy);
        File.Delete(_library.PathOf(New));
        _library.Video(New, height: 720);
        await ScanAsync();
        Assert.Equal(LibraryFileOrigin.Adopted, (await _lab.FileAsync(New)).Origin);
        File.Delete(_library.PathOf(New));
        File.Copy(copy, _library.PathOf(New));
        await ScanAsync();

        await ImportFilmAsync(BestRelease, height: 2160);
        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.Equal([New], Videos());
        Assert.Empty(_lab.SetAside());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scan_does_not_undo_an_upgrade_because_the_older_file_has_another_name(bool isOutOfTheRecycleFolder)
    {
        await ImportFilmAsync(OldRelease, height: 720);
        await ScanAsync();
        if (!isOutOfTheRecycleFolder)
        {
            _library.Move(Old, Renamed);
        }

        await ImportFilmAsync(NewRelease);
        if (isOutOfTheRecycleFolder)
        {
            PutBackAs(Renamed);
        }

        await ScanAsync();
        await ScanAsync();

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(Renamed)).State);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        // An extra copy from then on, which goes when somebody says so and not with the next upgrade.
        await ImportFilmAsync(BestRelease, height: 2160);
        Assert.Contains(Renamed, Videos());
        Assert.DoesNotContain(New, Videos());

        // Nothing says whether it was only renamed or came out of the recycle folder, so it is left alone.
        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.Equal([Renamed], Videos());
    }

    [Fact]
    public async Task What_landed_after_the_library_was_moved_is_found_when_it_moves_again()
    {
        await ImportEpisodeAsync("720p.WEB.x264-OLD");
        await ScanAsync();
        await MoveTheLibraryAsync("another disk");
        await ScanAsync();
        await ImportEpisodeAsync("1080p.BluRay.x264-GRP");
        await ScanAsync();

        await MoveTheLibraryAsync("yet another disk");
        await ScanAsync();

        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.RemoveWorkAsync(_show, deleteFiles: true);
        Assert.Empty(Videos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_better_file_of_two_episodes_lands_after_the_library_was_moved(bool isScanned)
    {
        await ImportFilmAsync(OldRelease);
        await ImportDoubleAsync("1080p.WEB.x264-OLD");
        await ScanAsync();
        await MoveTheLibraryAsync("another disk");
        await ScanAsync();
        await ImportEpisodeAsync("2160p.WEB.x265-GRP");
        if (isScanned)
        {
            await ScanAsync();
        }

        await ImportDoubleAsync("2160p.BluRay.x265-NEW");

        var jobs = await _lab.WithAsync<ImportDbContext, List<ImportJob>>(database => database.Jobs.AsNoTracking().ToListAsync());
        Assert.All(jobs, job => Assert.Equal((ImportJobState.Registered, null), (job.State, job.ReasonCode)));
        Assert.Equal([Old, Both], Videos());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task The_only_file_with_an_episode_stays_although_an_older_one_in_its_place_had_less()
    {
        await ImportDoubleAsync("1080p.WEB.x264-OLD");
        await ScanAsync();
        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(
                ids, new LibraryAssignment(LibraryFileKind.Series, Provider: "tvdb", ExternalId: "201", Season: 1, Episodes: [2]), adopt: true),
            Both);
        await ImportDoubleAsync("2160p.WEB.x265-GRP");
        Assert.Single(_lab.SetAside());

        await _lab.FinishEpisodesAsync(_show, [_episodes[1]], "Northern.Line.S01E02.2160p.BluRay.x265-NEW.mkv");

        Assert.Equal([Both, Second], Videos());
        Assert.Single(_lab.SetAside());
    }

    /// <summary>
    /// A registration that an earlier version queued does not say when the file landed. The library then plays
    /// the last one it heard of, and the better one is still not to go because of that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_better_film_is_not_set_aside_because_the_library_hears_late_of_an_older_one(bool saysWhenItLanded)
    {
        var staged = new MediaTree(_lab.PathOf("staging")).Video($"{OldRelease}.mkv", height: 720);
        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new ProcessCompletedDownloadCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), _film, _film, staged, [_film]), "first"));
        do
        {
            await PutOffRegistrationsAsync(_lab.Clock.GetUtcNow().AddDays(30));
        }
        while (await _lab.WithAsync<CommandProcessor, int>(processor => processor.ProcessBatchAsync())
            + await _lab.WithAsync<OutboxRelay, int>(relay => relay.ProcessBatchAsync()) > 0);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await ImportFilmAsync(NewRelease);
        Assert.Equal(New, await _lab.PlayedForAsync(_film));

        if (!saysWhenItLanded)
        {
            await _lab.WithAsync<OperationsDbContext>(database => database.Database.ExecuteSqlAsync(
                $"UPDATE operations.command SET payload = payload - 'landedAt' WHERE command_type = 'library.register-media-asset'"));
        }

        await PutOffRegistrationsAsync(null);
        await _lab.SettleAsync();

        Assert.Equal(saysWhenItLanded ? New : Old, await _lab.PlayedForAsync(_film));
        Assert.Equal(saysWhenItLanded ? [New] : [New, Old], Videos());
        Assert.Equal(saysWhenItLanded ? 1 : 0, _lab.SetAside().Count);
    }

    // -- helpers ----------------------------------------------------------------------------------

    private IReadOnlyList<string> Videos() =>
        [.. Directory.EnumerateFiles(_library.Root, "*.mkv", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(_library.Root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(file => !file.StartsWith(".recycle/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    private async Task ImportFilmAsync(string release, int height = 1080)
    {
        await _lab.FinishDownloadAsync(_film, $"{release}.mkv", height);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    private async Task ImportEpisodeAsync(string quality)
    {
        await _lab.FinishEpisodesAsync(_show, [_episodes[0]], $"Northern.Line.S01E01.{quality}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    private async Task ImportDoubleAsync(string quality)
    {
        await _lab.FinishEpisodesAsync(_show, _episodes, $"Northern.Line.S01E01E02.{quality}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    private async Task ImportSeasonAsync(string quality)
    {
        await _lab.FinishEpisodesAsync(
            _show, _episodes, $"Northern.Line.S01.{quality}", $"Northern.Line.S01E01.{quality}.mkv", $"Northern.Line.S01E02.{quality}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    private Task PutOffRegistrationsAsync(DateTimeOffset? until) => _lab.WithAsync<OperationsDbContext, int>(database => database.Commands
        .Where(command => command.CommandType == "library.register-media-asset" && command.State == CommandState.Queued)
        .ExecuteUpdateAsync(set => set.SetProperty(command => command.RunAfter, until)));

    private void PutBackAs(string relativePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_library.PathOf(relativePath))!);
        File.Move(Assert.Single(_lab.SetAside()), _library.PathOf(relativePath));
    }

    private async Task MoveTheLibraryAsync(string to)
    {
        var library = _lab.PathOf(to);
        Directory.Move(_library.Root, library);
        _library = new MediaTree(library);
        await _lab.RestartAsync(library);
    }

    private async Task ScanAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(_managed)).State);
    }
}
