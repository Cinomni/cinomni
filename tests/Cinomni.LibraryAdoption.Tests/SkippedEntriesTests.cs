using System.Globalization;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>What a scan leaves out is not lost: how many entries, why, and the first of their names.</summary>
public sealed class SkippedEntriesTests : IAsyncLifetime
{
    private const int Films = 12;

    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_skipped", options =>
        {
            options.BatchSize = 5;
            options.MaxDepth = 4;
        });
        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task Every_entry_left_out_is_counted_under_the_reason_it_was_left_out_for()
    {
        _lab.Media.Video("Copper Sky (2011)/Copper Sky (2011).mkv");
        _lab.Media.Video("Copper Sky (2011)/Copper Sky (2011)-trailer.mkv");
        _lab.Media.Video("Copper Sky (2011)/Extras/deleted scene.mkv");
        _lab.Media.Write("Copper Sky (2011)/Copper Sky (2011).srt", "subtitles");
        _lab.Media.Write("Copper Sky (2011)/.DS_Store", "hidden");
        _lab.Media.Write("Lantern Road (1987).mkv", "tiny");
        _lab.Media.Write("Paper Boat (1999).mkv.part", "half of it");
        _lab.Media.Video("@eaDir/thumbnail.mkv");
        _lab.Media.Video("1/2/3/4/too deep (2011).mkv");
        File.CreateSymbolicLink(_lab.Media.PathOf("shortcut (2011).mkv"), _lab.Media.PathOf("Lantern Road (1987).mkv"));

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((1, 8, 1), (scan.Seen, scan.Skipped, scan.Links));
        Assert.Equal(
            [
                "TooSmall 1 Lantern Road (1987).mkv",
                "ExtraFile 1 Copper Sky (2011)/Copper Sky (2011)-trailer.mkv",
                "ExtraFolder 1 Copper Sky (2011)/Extras",
                "Link 1 shortcut (2011).mkv",
                "TooDeep 1 1/2/3/4",
                "SystemFolder 1 @eaDir",
                "Hidden 1 Copper Sky (2011)/.DS_Store",
                "PartialDownload 1 Paper Boat (1999).mkv.part",
                "NotVideo 1 Copper Sky (2011)/Copper Sky (2011).srt",
            ],
            (await _lab.SkippedAsync(scan.Id)).Select(Describe));
    }

    [Fact]
    public async Task A_folder_full_of_other_things_is_counted_whole_and_named_only_so_far()
    {
        for (var picture = 0; picture < LibraryScanSkip.PathsKept + 30; picture++)
        {
            _lab.Media.Write($"{picture:000}.jpg", "a picture");
        }

        // As deep as a real one gets: the folders are what is cut, never the name of the file.
        var name = new string('n', 200) + ".nfo";
        _lab.Media.Write($"{new string('a', 200)}/{new string('b', 200)}/{name}", "a note");

        var scan = await _lab.ScanAsync(_folder);

        var skip = Assert.Single(await _lab.SkippedAsync(scan.Id));
        Assert.Equal((LibrarySkipReason.NotVideo, LibraryScanSkip.PathsKept + 31, LibraryScanSkip.PathsKept), (skip.Reason, skip.Total, skip.Paths.Length));
        Assert.Equal((skip.Total, "000.jpg"), (scan.Skipped, skip.Paths[0]));

        for (var picture = 0; picture < LibraryScanSkip.PathsKept + 30; picture++)
        {
            _lab.Media.Delete($"{picture:000}.jpg");
        }

        var kept = Assert.Single(Assert.Single(await _lab.SkippedAsync((await _lab.ScanAsync(_folder)).Id)).Paths);
        Assert.Equal(LibraryScanSkip.PathMaxLength, kept.Length);
        Assert.EndsWith("/" + name, kept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scan_that_is_picked_up_again_names_each_entry_once_and_the_list_outlives_the_process()
    {
        for (var film = 1; film <= Films; film++)
        {
            _lab.Media.Video($"{film:00} film ({1990 + film})/film.mkv");
            _lab.Media.Write($"{film:00} film ({1990 + film})/film.nfo", "a note");
        }

        var id = await _lab.RequestScanAsync(_folder);
        using var stop = new CancellationTokenSource();
        _lab.Probe.OnProbe = _ =>
        {
            if (_lab.Probe.Asked.Count >= 8)
            {
                stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _lab.ScanStepAsync(stop.Token));
        var halfway = await _lab.ScanOfAsync(id);
        Assert.InRange(halfway.Skipped, 1, Films - 1);

        _lab.Probe.OnProbe = null;
        await _lab.RestartAsync();
        await _lab.SettleAsync();

        Assert.Equal((LibraryScanState.Completed, Films), ((await _lab.ScanOfAsync(id)).State, (await _lab.ScanOfAsync(id)).Skipped));
        await _lab.RestartAsync();
        var skip = Assert.Single(await _lab.SkippedAsync(id));
        Assert.Equal(Films, skip.Total);
        Assert.Equal(Enumerable.Range(1, Films).Select(film => $"{film:00} film ({1990 + film})/film.nfo"), skip.Paths);
    }

    private static string Describe(LibraryScanSkip skip) =>
        string.Create(CultureInfo.InvariantCulture, $"{skip.Reason} {skip.Total} {string.Join('|', skip.Paths)}");
}
