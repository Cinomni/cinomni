using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>From a folder nobody at Cinomni has seen to titles that can be played.</summary>
public sealed class FirstScanTests : IAsyncLifetime
{
    private LibraryLab _lab = null!;

    public async Task InitializeAsync() => _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_first");

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task A_folder_is_read_shown_and_then_adopted()
    {
        _lab.Films.Add("101", "The Quiet Harbour", 1998);
        _lab.Films.Add("102", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [3, 2]);
        _lab.Media.Video("The Quiet Harbour (1998)/The Quiet Harbour (1998).mkv");
        _lab.Media.Video("Copper.Sky.2011.1080p.BluRay.x264-GRP.mkv");
        _lab.Media.Video("Northern Line (2010)/Season 01/Northern Line - S01E01.mkv", seconds: 2700);
        _lab.Media.Video("Northern Line (2010)/Season 01/Northern Line - S01E02-E03.mkv", seconds: 5400);
        _lab.Media.Write("The Quiet Harbour (1998)/The Quiet Harbour (1998).en.srt", "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        var before = _lab.Media.Inventory();

        var folder = await _lab.AddFolderAsync();
        var scan = await _lab.ScanAsync(folder);

        Assert.Equal((LibraryScanState.Completed, null), (scan.State, scan.Reason));
        Assert.Equal((4, 4, 4, 0), (scan.Seen, scan.New, scan.Matched, scan.NeedsReview));
        var files = await _lab.FilesAsync(folder);
        Assert.All(files, file => Assert.Equal((LibraryFileState.Matched, LibraryMatchConfidence.High), (file.State, file.Confidence)));
        Assert.Empty(await _lab.WorksAsync());
        Assert.Empty(await _lab.AssetsAsync());

        var result = await _lab.AdoptEverythingAsync(folder);

        Assert.Equal((4, 0), (result.Accepted, result.Skipped.Count));
        files = await _lab.FilesAsync(folder);
        Assert.All(files, file => Assert.Equal((LibraryFileState.Registered, null), (file.State, file.Reason)));
        var works = await _lab.WorksAsync();
        Assert.Equal(["Copper Sky", "Northern Line", "The Quiet Harbour"], works.Select(work => work.Title));
        var assets = await _lab.AssetsAsync();
        Assert.Equal(4, assets.Count);
        Assert.All(assets, asset => Assert.Equal(MediaFileOrigin.Adopted, asset.CurrentVersion!.Origin));
        Assert.Equal(2, assets.Single(asset => asset.CurrentVersion!.FullPath.Contains("E02-E03")).UnitLinks.Count);
        Assert.Equal(before, _lab.Media.Inventory());
        await _lab.AssertNothingWasAcquiredAsync();
    }
}
