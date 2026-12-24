using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Several files of one title. One of them is what the library plays; the others are on record, say what
/// they are, and are never registered a second time.
/// </summary>
public sealed class CopiesTests : IAsyncLifetime
{
    private const string Original = "Copper Sky (2011)/Copper Sky (2011) 1080p.mkv";
    private const string SameContent = "Copper Sky (2011)/Copper Sky (2011) backup.mkv";
    private const string Smaller = "Copper Sky (2011)/Copper Sky (2011) 720p.mkv";
    private const string Longer = "Copper Sky (2011)/Copper Sky (2011) Director's Cut 1080p.mkv";

    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_copies");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [10]);
        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task Extra_copies_are_named_for_what_they_are_and_not_registered()
    {
        _lab.Media.Video(Original);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var registered = await _lab.FileAsync(Original);

        _lab.Media.Video(SameContent, content: Original);
        _lab.Media.Video(Smaller, height: 720);
        _lab.Media.Video(Longer, seconds: 7000);
        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((3, 3), (scan.New, scan.Duplicates));
        await AssertCopyAsync(SameContent, LibraryDuplicateKind.SameContent);
        await AssertCopyAsync(Smaller, LibraryDuplicateKind.OtherQuality);
        await AssertCopyAsync(Longer, LibraryDuplicateKind.OtherEdition);
        Assert.Equal(0, (await _lab.AdoptEverythingAsync(_folder)).Accepted);
        Assert.Single(await _lab.AssetsAsync());
        Assert.Single(await _lab.WorksAsync());

        async Task AssertCopyAsync(string path, LibraryDuplicateKind kind)
        {
            var copy = await _lab.FileAsync(path);
            Assert.Equal((LibraryFileState.Duplicate, kind, registered.Id), (copy.State, copy.DuplicateKind, copy.DuplicateOfId));
            Assert.NotNull(copy.Detail);
        }
    }

    [Fact]
    public async Task Copies_that_were_there_from_the_start_never_become_two_titles()
    {
        _lab.Media.Video(Original);
        _lab.Media.Video(SameContent, content: Original);
        _lab.Media.Video(Smaller, height: 720);
        _lab.Media.Video(Longer, seconds: 7000);

        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);

        var files = await _lab.FilesAsync(_folder);
        Assert.Equal(
            (1, 3),
            (files.Count(file => file.State == LibraryFileState.Registered), files.Count(file => file.State == LibraryFileState.Duplicate)));
        Assert.Single(await _lab.AssetsAsync());
        Assert.Single(await _lab.WorksAsync());
    }

    [Fact]
    public async Task Another_copy_can_be_put_in_its_place_and_back()
    {
        _lab.Media.Video(Original);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        _lab.Media.Video(Smaller, height: 720);
        await _lab.ScanAsync(_folder);
        var asset = (await _lab.FileAsync(Original)).AssetId;

        await UseAsync(Smaller);
        await AssertPlayingAsync(Smaller, instead: Original);

        await UseAsync(Original);
        await AssertPlayingAsync(Original, instead: Smaller);

        // Nothing is settled again by the next scan.
        await _lab.ScanAsync(_folder);
        await AssertPlayingAsync(Original, instead: Smaller);

        async Task AssertPlayingAsync(string path, string instead)
        {
            // The asset is what people's progress hangs on, so it stays and changes file.
            Assert.Equal((LibraryFileState.Registered, asset), ((await _lab.FileAsync(path)).State, (await _lab.FileAsync(path)).AssetId));
            Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(instead)).State);
            var held = Assert.Single(await _lab.AssetsAsync(), candidate => candidate.State == MediaAssetState.Active);
            Assert.Equal((asset, _lab.Media.PathOf(path)), (held.Id, held.CurrentVersion!.FullPath));
            await _lab.AssertNothingWasAcquiredAsync();
        }
    }

    [Fact]
    public async Task The_best_copy_left_takes_over_when_the_one_in_use_is_gone()
    {
        _lab.Media.Video(Original);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        _lab.Media.Video(Smaller, height: 720);
        _lab.Media.Video(SameContent, content: Original);
        await _lab.ScanAsync(_folder);
        var asset = (await _lab.FileAsync(Original)).AssetId;
        File.Move(_lab.Media.PathOf(Original), _lab.PathOf("elsewhere"));

        await _lab.ScanAsync(_folder);

        var taken = await _lab.FileAsync(SameContent);
        Assert.Equal((LibraryFileState.Registered, asset), (taken.State, taken.AssetId));
        Assert.Equal(LibraryFileState.Missing, (await _lab.FileAsync(Original)).State);
        Assert.Equal(
            _lab.Media.PathOf(SameContent),
            Assert.Single(await _lab.AssetsAsync(), candidate => candidate.State == MediaAssetState.Active).CurrentVersion!.FullPath);

        // The one that was gone comes back as what it is now: one copy too many.
        File.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf(Original));
        await _lab.ScanAsync(_folder);
        Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(Original)).State);
        Assert.Equal((LibraryFileState.Registered, asset), ((await _lab.FileAsync(SameContent)).State, (await _lab.FileAsync(SameContent)).AssetId));
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task A_link_is_another_name_and_not_another_file()
    {
        _lab.Media.Video(Original);
        CreateHardLink(_lab.Media.PathOf(Original), _lab.Media.PathOf("Copper Sky (2011)/second name.mkv"));
        File.CreateSymbolicLink(_lab.Media.PathOf("shortcut (2011).mkv"), _lab.Media.PathOf(Original));
        Directory.CreateSymbolicLink(_lab.Media.PathOf("All films"), _lab.Media.PathOf("Copper Sky (2011)"));
        Directory.CreateSymbolicLink(_lab.Media.PathOf("loop"), _lab.Media.Root);
        // What a link leads to outside the folder is somebody else's.
        File.WriteAllText(_lab.PathOf("private.mkv"), "video seconds=6000 height=1080\n" + new string('x', 400));
        File.CreateSymbolicLink(_lab.Media.PathOf("Lantern Road (1987).mkv"), _lab.PathOf("private.mkv"));

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, 1, 1), (scan.State, scan.Seen, scan.New));
        Assert.Equal(5, scan.Links);
        Assert.Equal([(LibrarySkipReason.OtherName, 1), (LibrarySkipReason.Link, 4)], (await _lab.SkippedAsync(scan.Id)).Select(skip => (skip.Reason, skip.Total)));
        Assert.Single(await _lab.FilesAsync(_folder));
        Assert.Single(_lab.Probe.Asked);

        // And still, once it is known.
        scan = await _lab.ScanAsync(_folder);
        Assert.Equal((1, 1, 5), (scan.Seen, scan.Unchanged, scan.Links));
        Assert.Single(await _lab.FilesAsync(_folder));
    }

    [Fact]
    public async Task A_file_with_two_episodes_and_one_with_one_of_them_are_for_a_person_to_sort_out()
    {
        const string Both = "Northern Line/Season 01/Northern Line S01E01-E02.mkv";
        const string One = "Northern Line/Season 01/Northern Line S01E02.mkv";
        _lab.Media.Video(One);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        _lab.Media.Video(Both);

        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);

        var both = await _lab.FileAsync(Both);
        Assert.Equal((LibraryFileState.NeedsReview, LibraryReasons.EpisodesOverlap), (both.State, both.Reason));
        var version = both.Version;
        await _lab.ScanAsync(_folder);
        Assert.Equal(version, (await _lab.FileAsync(Both)).Version);

        // The bigger one can replace the smaller one; the other way round an episode would be lost.
        await UseAsync(Both);
        Assert.Equal(2, (await _lab.FileAsync(Both)).UnitIds.Length);
        Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(One)).State);
        await UseAsync(One);
        Assert.NotEqual(LibraryFileState.Registered, (await _lab.FileAsync(One)).State);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync(Both)).State);
    }

    [Fact]
    public async Task Leaving_out_the_copy_in_use_lets_another_one_in_and_taking_it_back_does_not_double_it()
    {
        _lab.Media.Video(Original);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        _lab.Media.Video(Smaller, height: 720);
        await _lab.ScanAsync(_folder);

        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), Original);
        Assert.Equal(LibraryFileState.Ignored, (await _lab.FileAsync(Original)).State);
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync(Smaller)).State);

        await _lab.ActAsync((actions, ids) => actions.RestoreAsync(ids), Original);
        await _lab.ScanAsync(_folder);
        Assert.Equal(LibraryFileState.Duplicate, (await _lab.FileAsync(Original)).State);
        Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
    }

    private async Task UseAsync(string path)
    {
        var id = (await _lab.FileAsync(path)).Id;
        var result = await _lab.WithAsync<LibraryFileActions, Result<LibraryActionResult>>(actions => actions.UseCopyAsync(id));
        Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.Message);
        await _lab.SettleAsync();
    }

    private static void CreateHardLink(string existing, string link)
    {
        using var process = System.Diagnostics.Process.Start("ln", [existing, link]);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
