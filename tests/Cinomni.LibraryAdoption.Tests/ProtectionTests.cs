using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Subtitles.Application;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Nothing Cinomni does may change a file it adopted. Each of these goes through one of the ways it has of
/// deleting, moving or writing files, and compares the folder before and after: names, content and dates.
/// </summary>
public sealed class ProtectionTests : IAsyncLifetime
{
    private const string Copper = "Copper Sky (2011)/Copper Sky (2011) 720p.mkv";

    /// <summary>A name the library's own naming rules would never write, and would repair.</summary>
    private const string Awkward = "Lantern Road: Part 1?/Lantern Road (1987) <old> .mkv";

    private LibraryLab _lab = null!;
    private Guid _folder;
    private IReadOnlyList<string> _before = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_protection");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [3]);
        _lab.Media.Video(Copper, height: 720);
        _lab.Media.Write("Copper Sky (2011)/Copper Sky (2011) 720p.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        _lab.Media.Write("Copper Sky (2011)/poster.jpg", "a picture");
        _lab.Media.Video(Awkward);
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E01.mkv");
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E02.mkv");
        // The folder is mounted read-only as a rule, and an attempt to write must not pass unnoticed.
        _lab.Media.SetWritable(false);
        _before = _lab.Media.Inventory();
        _folder = await _lab.AddFolderAsync();
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        Assert.All(await _lab.FilesAsync(_folder), file => Assert.Equal(LibraryFileState.Registered, file.State));
    }

    public async Task DisposeAsync()
    {
        _lab.Media.SetWritable(true);
        await _lab.DisposeAsync();
    }

    [Fact]
    public async Task Scanning_and_adopting_change_nothing_and_fetch_nothing()
    {
        await _lab.ScanAsync(_folder);
        await _lab.SweepAsync();

        Assert.Equal(_before, _lab.Media.Inventory());
        Assert.All(await _lab.WorksAsync(), work => Assert.NotNull(work.MetadataSnapshotId));
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_title_and_its_files_leaves_what_was_adopted(bool deleteFiles)
    {
        var film = await _lab.FileAsync(Copper);

        await _lab.RemoveWorkAsync(film.WorkId!.Value, deleteFiles);

        Assert.Equal(_before, _lab.Media.Inventory());
        Assert.Equal(MediaAssetState.Removed, (await _lab.AssetAsync(film.AssetId)).State);
        Assert.DoesNotContain(await _lab.WorksAsync(), work => work.Title == "Copper Sky");
        var left = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Ignored, LibraryReasons.WorkRemoved), (left.State, left.Reason));

        // It was taken out on purpose, so no scan brings it back. A person can.
        await _lab.ScanAsync(_folder);
        Assert.Equal(LibraryFileState.Ignored, (await _lab.FileAsync(Copper)).State);
        await _lab.ActAsync((actions, ids) => actions.RestoreAsync(ids), Copper);
        await _lab.AdoptEverythingAsync(_folder);
        var back = await _lab.FileAsync(Copper);
        Assert.Equal(LibraryFileState.Registered, back.State);
        Assert.Equal(MediaAssetState.Active, (await _lab.AssetAsync(back.AssetId)).State);
        Assert.Contains(await _lab.WorksAsync(), work => work.Title == "Copper Sky");
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task A_better_download_takes_its_place_in_the_library_and_not_on_the_disk()
    {
        var film = await _lab.FileAsync(Copper);

        await _lab.FinishDownloadAsync(film.WorkId!.Value, "Copper.Sky.2011.1080p.BluRay.x264-GRP.mkv");

        Assert.Equal(_before, _lab.Media.Inventory());
        var active = Assert.Single(await _lab.AssetsAsync(), asset => asset.WorkId == film.WorkId && asset.State == MediaAssetState.Active);
        Assert.StartsWith(_lab.Managed.Root, active.CurrentVersion!.FullPath, StringComparison.Ordinal);
        Assert.Equal(MediaFileOrigin.Imported, active.CurrentVersion!.Origin);
        await _lab.ScanAsync(_folder);
        var replaced = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Duplicate, LibraryReasons.Replaced), (replaced.State, replaced.Reason));

        // The title now has a file of each kind. Removing it with its files deletes only the downloaded one.
        await _lab.RemoveWorkAsync(film.WorkId!.Value, deleteFiles: true);
        Assert.False(File.Exists(active.CurrentVersion!.FullPath));
        Assert.Equal(_before, _lab.Media.Inventory());

        // Subtitles are looked for once more, for the file that was downloaded and never for the other.
        Assert.Equal(["ISubtitleProvider.SearchAsync"], _lab.Outside.All.Distinct());
    }

    [Fact]
    public async Task A_download_does_not_set_aside_a_file_put_in_the_library_by_hand_that_no_scan_has_seen()
    {
        const string Release = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
        var film = await _lab.FileAsync(Copper);
        _lab.Managed.Video($"{Release}/{Release}.mkv", seconds: 5400);
        var managedBefore = _lab.Managed.Inventory();

        await _lab.FinishDownloadAsync(film.WorkId!.Value, $"{Release}.mkv");

        // It lands beside it, and the other keeps its name, its date and its content.
        var after = _lab.Managed.Inventory();
        Assert.All(managedBefore.Where(entry => entry.Contains(".mkv ", StringComparison.Ordinal)), entry => Assert.Contains(entry, after));
        Assert.Empty(_lab.SetAside());
        Assert.Equal(_before, _lab.Media.Inventory());
    }

    [Fact]
    public async Task Repairing_the_names_of_the_library_does_not_touch_somebody_elses_names()
    {
        // One in the folder that was adopted, and one dropped by hand into the library itself.
        const string ByHand = "Copper Sky: again?/Copper Sky (2011) <mine> .mkv";
        _lab.Managed.Video(ByHand, seconds: 5400);
        var managed = await _lab.ManagedFolderAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(managed);
        await _lab.ActAsync((actions, ids) => actions.UseCopyAsync(ids.Single()), ByHand);
        Assert.Equal(
            (LibraryFileState.Registered, LibraryFileOrigin.Adopted),
            ((await _lab.FileAsync(ByHand)).State, (await _lab.FileAsync(ByHand)).Origin));
        var managedBefore = _lab.Managed.Inventory();

        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new RepairLibraryPathsCommand(Uuid7.New()), idempotencyKey: $"repair-library-paths:{Uuid7.New()}"));
        await _lab.SettleAsync();

        Assert.Equal(_before, _lab.Media.Inventory());
        Assert.Equal(managedBefore, _lab.Managed.Inventory());
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task Subtitles_beside_the_file_are_used_and_none_are_written()
    {
        var film = await _lab.FileAsync(Copper);

        var subtitle = Assert.Single((await _lab.AssetAsync(film.AssetId)).CurrentVersion!.Streams, stream => stream.Type == MediaStreamType.Subtitle);
        Assert.Equal((true, "en"), (subtitle.IsExternal, subtitle.Language));

        await _lab.WithAsync<SubtitleCatchUp>(async catchUp => Assert.Equal(0, await catchUp.EnqueueAsync()));
        await _lab.SettleAsync();
        Assert.Equal(_before, _lab.Media.Inventory());
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task Using_another_copy_leaving_out_and_removing_the_folder_change_nothing_on_the_disk()
    {
        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), Copper);
        await _lab.ActAsync(
            (actions, ids) => actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "103"), adopt: true),
            Awkward);

        await _lab.WithAsync<LibraryRootService>(async roots => Assert.True((await roots.RemoveAsync(_folder)).IsSuccess));
        await _lab.SettleAsync();

        Assert.Equal(_before, _lab.Media.Inventory());
        Assert.Empty(await _lab.FilesAsync(_folder));
        Assert.All(await _lab.AssetsAsync(), asset => Assert.Equal(MediaAssetState.Removed, asset.State));
        await _lab.AssertNothingWasAcquiredAsync();
    }
}
