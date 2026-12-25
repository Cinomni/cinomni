using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Another file at the place of an imported one is the household's, unless Cinomni put that one there as
/// well. What an import wrote down about each landing says which of the two it is.
/// </summary>
public sealed class ReplacedByHandTests : IAsyncLifetime
{
    private const string Release = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Copper = $"{Release}/{Release}.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _copper;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_replaced");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _copper = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.FinishDownloadAsync(_copper, $"{Release}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Theory]
    [InlineData("between two scans")]
    [InlineData("before the first scan")]
    [InlineData("once it was missing")]
    [InlineData("and could not be read at first")]
    public async Task A_file_put_in_the_place_of_an_import_plays_and_is_the_households(string replaced)
    {
        if (replaced != "before the first scan")
        {
            await _lab.ScanAsync(_managed);
        }

        if (replaced == "once it was missing")
        {
            File.Move(_lab.Managed.PathOf(Copper), _lab.PathOf("elsewhere"));
            await _lab.ScanAsync(_managed);
            File.Move(_lab.PathOf("elsewhere"), _lab.Managed.PathOf(Copper));
        }

        _lab.Managed.ReplaceByHand(Copper);
        if (replaced == "and could not be read at first")
        {
            _lab.Probe.Fails = Import.Probe.MediaProbeOutcome.Unavailable;
            await _lab.ScanAsync(_managed);
            Assert.Equal(LibraryFileOrigin.Adopted, (await _lab.FileAsync(Copper)).Origin);
            _lab.Probe.Fails = null;
        }

        await _lab.ScanAsync(_managed);
        await AssertPlaysAsync(Copper, MediaFileOrigin.Adopted, height: 2160);
        var before = _lab.Managed.Inventory();

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.Equal(before, _lab.Managed.Inventory());
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_is_not_deleted_before_a_scan_has_seen_it(bool scannedBefore)
    {
        if (scannedBefore)
        {
            await _lab.ScanAsync(_managed);
        }

        _lab.Managed.ReplaceByHand(Copper);
        var before = _lab.Managed.Inventory();

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.Equal(before, _lab.Managed.Inventory());
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upgrade_lands_beside_it_and_not_in_its_place(bool scannedAfter)
    {
        await _lab.ScanAsync(_managed);
        _lab.Managed.ReplaceByHand(Copper);
        if (scannedAfter)
        {
            await _lab.ScanAsync(_managed);
        }

        var own = await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper));

        await _lab.FinishDownloadAsync(_copper, $"again/{Release}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(own, await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper)));
        Assert.False(Directory.Exists(_lab.Managed.PathOf(".recycle")));
        var upgrade = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        Assert.Equal(MediaFileOrigin.Imported, upgrade.CurrentVersion!.Origin);
        Assert.NotEqual(_lab.Managed.PathOf(Copper), upgrade.CurrentVersion.FullPath);

        // The scan finds two files of the title, and the one that was downloaded goes on playing.
        await _lab.ScanAsync(_managed);
        var copy = await _lab.FileAsync(Copper);
        Assert.Equal(
            (LibraryFileState.Duplicate, LibraryReasons.Replaced, LibraryFileOrigin.Adopted), (copy.State, copy.Reason, copy.Origin));
        Assert.Equal(upgrade.Id, Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active).Id);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.Equal(own, await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper)));
        Assert.False(File.Exists(upgrade.CurrentVersion.FullPath));
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    // -- what Cinomni itself wrote there ----------------------------------------------------------

    [Fact]
    public async Task An_upgrade_that_took_the_same_place_is_an_import()
    {
        await _lab.ScanAsync(_managed);
        await _lab.FinishDownloadAsync(_copper, $"again/{Release}.mkv", height: 2160);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));

        await _lab.ScanAsync(_managed);

        await AssertPlaysAsync(Copper, MediaFileOrigin.Imported, height: 2160);
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.False(File.Exists(_lab.Managed.PathOf(Copper)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upgrade_that_landed_and_was_cut_short_before_it_was_written_down_is_an_import(bool scannedBefore)
    {
        if (scannedBefore)
        {
            await _lab.ScanAsync(_managed);
        }

        var known = scannedBefore ? await _lab.FileAsync(Copper) : null;
        var download = await LandWithoutWritingItDownAsync($"again/{Release}.mkv");
        await _lab.ScanAsync(_managed);

        // Nobody can say yet whose file it is, so nothing is said about it.
        Assert.Equal(known?.Version, (await _lab.FilesAsync(_managed)).SingleOrDefault()?.Version);

        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(download, idempotencyKey: $"process-completed-download:{download.DownloadTaskId}"));
        await _lab.RestartAsync();
        await _lab.SettleAsync();
        await _lab.ScanAsync(_managed);

        // It found its own work and carried on from there, without a second file.
        await AssertPlaysAsync(Copper, MediaFileOrigin.Imported, height: 2160);
        Assert.Single(Directory.GetFiles(_lab.Managed.Root, "*.mkv", SearchOption.AllDirectories), path => !path.Contains(".recycle", StringComparison.Ordinal));
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.False(File.Exists(_lab.Managed.PathOf(Copper)));
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    [Fact]
    public async Task A_file_with_another_date_is_not_known_to_be_the_import_any_more_and_stays()
    {
        await _lab.ScanAsync(_managed);
        File.SetLastWriteTimeUtc(_lab.Managed.PathOf(Copper), new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc));

        await _lab.ScanAsync(_managed);

        // The date is all that says whether something was written behind the beginning. It plays as before, and
        // from now on it is the household's.
        await AssertPlaysAsync(Copper, MediaFileOrigin.Adopted, height: 1080);
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Assert.True(File.Exists(_lab.Managed.PathOf(Copper)));
    }

    private async Task AssertPlaysAsync(string relativePath, MediaFileOrigin origin, int height)
    {
        var asset = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        var version = asset.CurrentVersion!;
        Assert.Equal(
            (_copper, _lab.Managed.PathOf(relativePath), origin, (int?)height),
            (asset.WorkId, version.FullPath, version.Origin, version.Streams.Single(stream => stream.Type == MediaStreamType.Video).Height));
        var file = await _lab.FileAsync(relativePath);
        Assert.Equal(
            (LibraryFileState.Registered, asset.Id, origin == MediaFileOrigin.Adopted ? LibraryFileOrigin.Adopted : LibraryFileOrigin.Imported),
            (file.State, file.AssetId, file.Origin));
    }

    /// <summary>
    /// What an import leaves behind when the process ends after the file is in its place and before the
    /// attempt is saved: the old copy set aside, the new one landed, and a job that says neither.
    /// </summary>
    private async Task<ProcessCompletedDownloadCommand> LandWithoutWritingItDownAsync(string name)
    {
        var staged = new MediaTree(_lab.PathOf("staging")).Video(name, height: 2160);
        var download = new ProcessCompletedDownloadCommand(Uuid7.New(), Uuid7.New(), Uuid7.New(), _copper, _copper, staged, [_copper]);
        await _lab.WithAsync<ImportDbContext>(async database =>
        {
            database.Jobs.Add(ImportJob.Create(
                download.DownloadTaskId, download.IntentId, download.AttemptId, _copper, _copper, staged, _lab.Clock.GetUtcNow(), [_copper]));
            await database.SaveChangesAsync();
        });
        await _lab.WriteDownAsync(staged, FileOperationType.Recycle, _lab.Managed.PathOf(Copper), _lab.Managed.PathOf($".recycle/{Release}.mkv"));
        _lab.Managed.Move(Copper, $".recycle/{Release}.mkv");
        await _lab.WriteDownAsync(staged, FileOperationType.Hardlink, staged, _lab.Managed.PathOf(Copper));
        File.Copy(staged, _lab.Managed.PathOf(Copper));
        return download;
    }
}
