using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A better version is usually named after its own release, so it lands beside the file it replaces and not
/// on top of it. The one it replaces goes to the recycle folder all the same, unless anybody still has a use
/// for it or it is not certain to be a file that Cinomni put there.
/// </summary>
public sealed class SupersededFileTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string BestRelease = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";
    private const string Best = $"{BestRelease}/{BestRelease}.mkv";
    private const string Both = "Harbour Watch (2014)/Season 01/Harbour Watch - S01E01-E02 - Part 1.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_superseded");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [6]);
        _lab.Shows.Add("202", "Harbour Watch", 2014, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("Copper Sky", 2011, "103");
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task A_film_that_is_replaced_under_another_name_goes_to_the_recycle_folder()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        await ScanAsync();
        var content = await File.ReadAllTextAsync(_lab.Managed.PathOf(Old));
        _lab.Managed.Write($"{OldRelease}/{OldRelease}.en.srt", "1");

        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.False(File.Exists(_lab.Managed.PathOf(Old)));
        var recycled = Assert.Single(_lab.SetAside());
        Assert.EndsWith($"-{OldRelease}.mkv", recycled, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllTextAsync(recycled));
        // Only the film goes, as when the new one takes its very path.
        Assert.True(File.Exists(_lab.Managed.PathOf($"{OldRelease}/{OldRelease}.en.srt")));
        var operation = Assert.Single(await OperationsAsync(), operation => operation.Type == FileOperationType.Recycle);
        Assert.Equal(
            (_lab.Managed.PathOf(Old), recycled, FileOperationState.Verified, true),
            (operation.FromPath, operation.ToPath, operation.State, operation.Verified));

        // No scan takes it for a file that was lost.
        await ScanAsync();
        Assert.Equal([New], (await _lab.FilesAsync(_managed)).Select(file => file.RelativePath));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingWasDownloadedAsync();
    }

    [Fact]
    public async Task Every_version_goes_when_the_next_one_has_arrived()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");
        await _lab.FinishDownloadAsync(_film, $"{BestRelease}.mkv", height: 2160);

        Assert.Equal(Best, await _lab.PlayedForAsync(_film));
        Assert.Equal([Best], Videos());
        Assert.Equal(2, _lab.SetAside().Count);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task A_title_removed_with_its_files_is_not_offered_again_because_of_one_it_had_before()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        await ScanAsync();

        Assert.Empty(Videos());
        Assert.Empty(await _lab.FilesAsync(_managed));
        Assert.Single(_lab.SetAside());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_file_of_two_episodes_stays_until_both_are_replaced(int scans)
    {
        var show = await _lab.AddShowAsync("Harbour Watch", 2014, "202");
        var parts = (await _lab.EpisodesAsync(show)).Select(episode => episode.Id).ToArray();
        await _lab.FinishEpisodesAsync(show, parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");
        await ScanAsync();
        Assert.Equal([Both], Videos());

        await _lab.FinishEpisodesAsync(show, [parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");
        Assert.True(File.Exists(_lab.Managed.PathOf(Both)), "It is the only file with the second episode.");
        Assert.Empty(_lab.SetAside());
        // Days can pass until the other one arrives, and each scan has its own idea of what is left there.
        for (var day = 0; day < scans; day++)
        {
            await ScanAsync();
        }

        await _lab.FinishEpisodesAsync(show, [parts[1]], "Harbour.Watch.S01E02.1080p.BluRay.x264-GRP.mkv");
        Assert.False(File.Exists(_lab.Managed.PathOf(Both)));
        Assert.Single(_lab.SetAside());
        Assert.Equal(2, Videos().Count);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task A_season_that_brings_both_episodes_replaces_the_file_that_had_them()
    {
        var show = await _lab.AddShowAsync("Harbour Watch", 2014, "202");
        var parts = (await _lab.EpisodesAsync(show)).Select(episode => episode.Id).ToArray();
        await _lab.FinishEpisodesAsync(show, parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");

        await _lab.FinishEpisodesAsync(
            show, parts, "Harbour.Watch.S01.1080p.BluRay.x264-GRP", "Harbour.Watch.S01E01.1080p.mkv", "Harbour.Watch.S01E02.1080p.mkv");

        Assert.Equal(2, Videos().Count);
        Assert.EndsWith(Path.GetFileName(Both), Assert.Single(_lab.SetAside()), StringComparison.Ordinal);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_of_which_somebody_said_something_else_meanwhile_stays(bool isLeftOut)
    {
        var show = await _lab.AddShowAsync("Harbour Watch", 2014, "202");
        var parts = (await _lab.EpisodesAsync(show)).Select(episode => episode.Id).ToArray();
        await _lab.FinishEpisodesAsync(show, parts, "Harbour.Watch.S01E01E02.720p.WEB.x264-OLD.mkv");
        await ScanAsync();
        await _lab.FinishEpisodesAsync(show, [parts[0]], "Harbour.Watch.S01E01.1080p.BluRay.x264-GRP.mkv");
        await ScanAsync();
        await _lab.ActAsync(
            (actions, ids) => isLeftOut
                ? actions.IgnoreAsync(ids)
                : actions.AssignAsync(
                    ids, new LibraryAssignment(LibraryFileKind.Series, Provider: "tvdb", ExternalId: "201", Season: 1, Episodes: [1])),
            Both);
        // Said and not accepted yet, so nothing plays the file as that.
        Assert.Equal(isLeftOut ? LibraryFileState.Ignored : LibraryFileState.Matched, (await _lab.FileAsync(Both)).State);

        await _lab.FinishEpisodesAsync(show, [parts[1]], "Harbour.Watch.S01E02.1080p.BluRay.x264-GRP.mkv");

        Assert.NotNull(await _lab.PlayedForAsync(parts[1]));
        Assert.True(File.Exists(_lab.Managed.PathOf(Both)));
        Assert.Empty(_lab.SetAside());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_somebody_had_stays_where_it_is(bool isInTheLibrary)
    {
        const string Theirs = "Copper Sky (2011)/Copper Sky (2011).mkv";
        var tree = isInTheLibrary ? _lab.Managed : _lab.Media;
        tree.Video(Theirs, height: 720);
        var folder = isInTheLibrary ? _managed : await _lab.AddFolderAsync();
        await ScanAsync(folder);
        await _lab.AdoptEverythingAsync(folder);
        Assert.Equal(MediaFileOrigin.Adopted, Assert.Single(await _lab.AssetsAsync()).CurrentVersion!.Origin);
        var before = tree.Inventory().Where(entry => entry.Contains(".mkv", StringComparison.Ordinal)).ToList();

        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.Subset(tree.Inventory().ToHashSet(), before.ToHashSet());
        Assert.Empty(_lab.SetAside());
    }

    [Fact]
    public async Task A_file_that_took_the_place_of_the_imported_one_is_not_moved()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        // Another edition under the same name, and no scan has noticed yet.
        File.Delete(_lab.Managed.PathOf(Old));
        _lab.Managed.Video(Old, content: "the director's cut");

        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.Contains("director's cut", await File.ReadAllTextAsync(_lab.Managed.PathOf(Old)), StringComparison.Ordinal);
        Assert.Empty(_lab.SetAside());
    }

    [Fact]
    public async Task A_file_of_the_folder_that_was_the_library_before_is_not_moved()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        Directory.CreateDirectory(_lab.PathOf("another"));
        await _lab.RestartAsync(_lab.PathOf("another"));
        await _lab.ConfirmLibraryAsync();

        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        Assert.True(File.Exists(Path.Combine(_lab.PathOf("another"), New)));
        Assert.True(File.Exists(_lab.Managed.PathOf(Old)));
        Assert.Empty(_lab.SetAside());
        Assert.False(Directory.Exists(Path.Combine(_lab.PathOf("another"), ".recycle")));
    }

    [Fact]
    public async Task A_file_reached_through_a_link_is_not_moved()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", height: 720);
        Directory.Move(_lab.Managed.PathOf(OldRelease), _lab.Managed.PathOf("Kept"));
        Directory.CreateSymbolicLink(_lab.Managed.PathOf(OldRelease), _lab.Managed.PathOf("Kept"));

        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.True(File.Exists(_lab.Managed.PathOf($"Kept/{OldRelease}.mkv")));
        Assert.Empty(_lab.SetAside());
    }

    private Task ScanAsync() => ScanAsync(_managed);

    private async Task ScanAsync(Guid folder)
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(folder)).State);
    }

    /// <summary>The videos of the library, without those in the recycle folder.</summary>
    private List<string> Videos() =>
    [
        .. Directory.EnumerateFiles(_lab.Managed.Root, "*.mkv", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(_lab.Managed.Root, path))
            .Where(path => !path.StartsWith(".recycle", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal),
    ];

    private Task<List<FileOperation>> OperationsAsync() =>
        _lab.WithAsync<ImportDbContext, List<FileOperation>>(database => database.Operations.AsNoTracking().ToListAsync());
}
