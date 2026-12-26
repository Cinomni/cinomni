using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The library Cinomni imports into is scanned by the same code. What Cinomni put there is recognised and
/// not discovered; what somebody else put there is offered like the files of any other folder.
/// </summary>
public sealed class ManagedFolderTests : IAsyncLifetime
{
    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _copper;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_managed");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _managed = await _lab.ManagedFolderAsync();
        _copper = await AddWorkAsync();
        await _lab.FinishDownloadAsync(_copper, "Copper.Sky.2011.1080p.BluRay.x264-GRP.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task What_was_imported_is_recognised_and_stays_what_it_is()
    {
        var asset = Assert.Single(await _lab.AssetsAsync());
        _lab.Probe.Forget();

        var scan = await _lab.ScanAsync(_managed);

        Assert.Equal((LibraryScanState.Completed, 1, 0, 0), (scan.State, scan.Seen, scan.Matched, scan.NeedsReview));
        var file = Assert.Single(await _lab.FilesAsync(_managed));
        Assert.Equal(
            (LibraryFileState.Registered, LibraryFileOrigin.Imported, asset.Id, _copper),
            (file.State, file.Origin, file.AssetId, file.WorkId!.Value));
        // Recognising it takes no analysis and tells nobody anything.
        Assert.Empty(_lab.Probe.Asked);
        Assert.Equal(asset.Version, Assert.Single(await _lab.AssetsAsync()).Version);

        scan = await _lab.ScanAsync(_managed);
        Assert.Equal((1, 1), (scan.Seen, scan.Unchanged));
        Assert.Equal(file.Version, Assert.Single(await _lab.FilesAsync(_managed)).Version);
    }

    [Fact]
    public async Task An_import_that_is_gone_is_missing_and_one_renamed_by_hand_is_not()
    {
        await _lab.ScanAsync(_managed);
        var before = Assert.Single(await _lab.FilesAsync(_managed));

        _lab.Managed.Move(before.RelativePath, "somewhere else/Copper Sky (2011).mkv");
        await _lab.ScanAsync(_managed);
        var file = Assert.Single(await _lab.FilesAsync(_managed));
        Assert.Equal((before.Id, before.AssetId, LibraryFileState.Registered), (file.Id, file.AssetId, file.State));
        Assert.Equal(
            (MediaAssetState.Active, _lab.Managed.PathOf(file.RelativePath), MediaFileOrigin.Imported),
            (await PlayingAsync(file.AssetId)));

        File.Move(_lab.Managed.PathOf(file.RelativePath), _lab.PathOf("elsewhere"));
        await _lab.ScanAsync(_managed);
        Assert.Equal(LibraryFileState.Missing, Assert.Single(await _lab.FilesAsync(_managed)).State);
        Assert.Equal(MediaAssetState.Missing, (await _lab.AssetAsync(before.AssetId)).State);

        // The title is downloaded again: it is the same title, and the file that was lost is not waited for.
        await _lab.FinishDownloadAsync(_copper, "Copper.Sky.2011.2160p.BluRay.x265-NEW.mkv", height: 2160);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        var active = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        var registered = Assert.Single(await _lab.FilesAsync(_managed), candidate => candidate.State == LibraryFileState.Registered);
        Assert.Equal(active.Id, registered.AssetId);
    }

    /// <summary>
    /// What an upgrade from a version without library folders finds: the import is on record in the library, no
    /// scan ever met its file, and the file has been deleted since.
    /// </summary>
    [Fact]
    public async Task An_import_that_was_gone_before_the_first_scan_is_missing_and_is_itself_when_it_returns()
    {
        var asset = Assert.Single(await _lab.AssetsAsync());
        var path = asset.CurrentVersion!.FullPath;
        File.Move(path, _lab.PathOf("elsewhere"));

        var scan = await _lab.ScanAsync(_managed);

        Assert.Equal((LibraryScanState.Completed, 0, 1), (scan.State, scan.Seen, scan.Missing));
        var file = Assert.Single(await _lab.FilesAsync(_managed));
        Assert.Equal(
            (LibraryFileState.Missing, LibraryFileOrigin.Imported, asset.Id, _copper),
            (file.State, file.Origin, file.AssetId, file.WorkId!.Value));
        Assert.Equal(MediaAssetState.Missing, (await _lab.AssetAsync(asset.Id)).State);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();

        // Said once: the next scan has nothing to add.
        Assert.Equal(0, (await _lab.ScanAsync(_managed)).Missing);

        File.Move(_lab.PathOf("elsewhere"), path);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        var back = Assert.Single(await _lab.FilesAsync(_managed));
        Assert.Equal((file.Id, asset.Id, LibraryFileState.Registered), (back.Id, back.AssetId, back.State));
        Assert.Equal((MediaAssetState.Active, path, MediaFileOrigin.Imported), await PlayingAsync(asset.Id));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task A_copy_in_an_adopted_folder_takes_over_from_an_import_no_scan_met()
    {
        const string Copy = "Copper Sky (2011)/Copper Sky (2011).mkv";
        var asset = Assert.Single(await _lab.AssetsAsync());
        File.Delete(asset.CurrentVersion!.FullPath);
        _lab.Media.Video(Copy, height: 720);
        await _lab.ScanAsync(await _lab.AddFolderAsync());
        Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(Copy)).State);

        await _lab.ScanAsync(_managed);

        var file = await _lab.FileAsync(Copy);
        Assert.Equal((LibraryFileState.Registered, asset.Id), (file.State, file.AssetId));
        Assert.Equal((MediaAssetState.Active, _lab.Media.PathOf(Copy), MediaFileOrigin.Adopted), await PlayingAsync(asset.Id));
    }

    [Fact]
    public async Task Imports_no_scan_met_are_not_missing_while_the_library_is_away()
    {
        var asset = Assert.Single(await _lab.AssetsAsync());
        var away = _lab.PathOf("away");
        Directory.Move(_lab.Managed.Root, away);
        Directory.CreateDirectory(_lab.Managed.Root);

        Assert.Equal(LibraryScanState.Failed, (await _lab.ScanAsync(_managed)).State);

        Assert.Empty(await _lab.FilesAsync(_managed));
        Assert.Equal(MediaAssetState.Active, (await _lab.AssetAsync(asset.Id)).State);
    }

    [Fact]
    public async Task A_file_dropped_in_by_hand_is_offered_once_it_is_complete()
    {
        const string Path = "Lantern Road (1987)/Lantern Road (1987).mkv";
        _lab.Managed.Video(Path);
        // It appeared this very moment, whatever its own date says.
        _lab.Clock.Advance(-TimeSpan.FromMinutes(10));

        var scan = await _lab.ScanAsync(_managed);

        Assert.Equal((1, LibraryReasons.FilesSettling), (scan.Seen, scan.Reason));
        Assert.DoesNotContain(await _lab.FilesAsync(_managed), known => known.RelativePath == Path);
        var arriving = Assert.Single(await _lab.SkippedAsync(scan.Id));
        Assert.Equal((LibrarySkipReason.Settling, Path), (arriving.Reason, Assert.Single(arriving.Paths)));

        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        scan = await _lab.ScanAsync(_managed);
        Assert.Equal((2, 1), (scan.Seen, scan.Matched));
        Assert.Equal(LibraryFileState.Matched, (await _lab.FileAsync(Path)).State);

        await _lab.AdoptEverythingAsync(_managed);
        var file = await _lab.FileAsync(Path);
        Assert.Equal((LibraryFileState.Registered, LibraryFileOrigin.Adopted), (file.State, file.Origin));
        Assert.Equal((MediaAssetState.Active, _lab.Managed.PathOf(Path), MediaFileOrigin.Adopted), await PlayingAsync(file.AssetId));

        // Import would have put it exactly there, and it is not an import: deleting the title spares it.
        await _lab.RemoveWorkAsync(file.WorkId!.Value, deleteFiles: true);
        Assert.True(File.Exists(_lab.Managed.PathOf(Path)));
    }

    [Fact]
    public async Task What_was_recycled_or_belongs_to_the_system_is_not_media()
    {
        _lab.Managed.Video(".recycle/Lantern Road (1987).mkv");
        _lab.Managed.Video("@eaDir/Lantern Road (1987).mkv");
        _lab.Managed.Video("lost+found/Lantern Road (1987).mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));

        var scan = await _lab.ScanAsync(_managed);

        Assert.Equal((1, 1), (scan.Seen, (await _lab.FilesAsync(_managed)).Count));
    }

    [Fact]
    public async Task The_managed_folder_cannot_be_removed()
    {
        await _lab.WithAsync<LibraryRootService>(async roots =>
            Assert.Equal(LibraryFolderErrors.ManagedRoot, (await roots.RemoveAsync(_managed)).Error));
    }

    private async Task<(MediaAssetState State, string Path, MediaFileOrigin Origin)> PlayingAsync(Guid assetId)
    {
        var asset = await _lab.AssetAsync(assetId);
        return (asset.State, asset.CurrentVersion!.FullPath, asset.CurrentVersion!.Origin);
    }

    private async Task<Guid> AddWorkAsync()
    {
        var added = await _lab.WithAsync<Catalog.Contracts.ICatalogCommands, Kernel.Results.Result<Catalog.Contracts.WorkId>>(catalog =>
            catalog.AddMovieAsync("Copper Sky", 2011, [new Catalog.Contracts.ExternalId(Catalog.Contracts.MetadataProvider.Tmdb, "103")], monitored: false));
        await _lab.SettleAsync();
        return added.Value.Value;
    }
}
