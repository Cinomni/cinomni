using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>Adding a folder, saying why one cannot be added, and forgetting one that was.</summary>
public sealed class FolderTests : IAsyncLifetime
{
    private const string Copper = "Copper Sky (2011).mkv";

    private LibraryLab _lab = null!;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_folders");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Media.Video(Copper);
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task Every_folder_that_cannot_be_added_says_why()
    {
        File.WriteAllText(_lab.PathOf("a file"), "text");
        Directory.CreateDirectory(_lab.PathOf("locked"), UnixFileMode.None);
        Directory.CreateSymbolicLink(_lab.PathOf("shortcut to the library"), _lab.Managed.Root);

        Assert.Equal("import.library_path_required", await RefusalAsync("  "));
        Assert.Equal("import.library_path_not_absolute", await RefusalAsync("films"));
        Assert.Equal("import.library_path_not_found", await RefusalAsync(_lab.PathOf("nowhere")));
        Assert.Equal("import.library_path_not_a_folder", await RefusalAsync(_lab.PathOf("a file")));
        Assert.Equal("import.library_path_not_readable", await RefusalAsync(_lab.PathOf("locked")));
        Assert.Equal("import.library_path_system", await RefusalAsync("/"));
        Assert.Equal("import.library_path_system", await RefusalAsync("/etc"));
        Assert.Equal("import.library_path_in_library", await RefusalAsync(_lab.Managed.Root));
        Assert.Equal("import.library_path_in_library", await RefusalAsync(_lab.PathOf("shortcut to the library")));
        // What holds the library holds it, whatever else is in there.
        Assert.Equal("import.library_path_in_library", await RefusalAsync(_lab.PathOf(string.Empty)));

        Directory.Delete(_lab.PathOf("locked"));
    }

    [Fact]
    public async Task A_folder_is_added_once_and_neither_its_parts_nor_what_holds_it_again()
    {
        Directory.CreateDirectory(_lab.Media.PathOf("films/new"));
        var added = await AddAsync(_lab.Media.PathOf("films/"));
        Assert.True(added.IsSuccess);
        Assert.Equal((_lab.Media.PathOf("films"), LibraryRootKind.Adopted, false), (added.Value.Path, added.Value.Kind, added.Value.AutoAdopt));

        Assert.Equal("import.library_path_already_added", await RefusalAsync(_lab.Media.PathOf("films")));
        Assert.Equal("import.library_path_already_added", await RefusalAsync(_lab.Media.PathOf("films/new")));
        Assert.Equal("import.library_path_already_added", await RefusalAsync(_lab.Media.Root));
    }

    [Fact]
    public async Task What_can_be_added_is_suggested_with_what_is_wrong_with_the_rest()
    {
        await _lab.AddFolderAsync();
        Directory.CreateDirectory(_lab.PathOf("another"));
        Directory.CreateDirectory(_lab.PathOf("locked"), UnixFileMode.None);

        var suggestions = await _lab.WithAsync<LibraryRootService, IReadOnlyList<LibraryFolderSuggestion>>(roots => roots.SuggestAsync());

        // The library itself is a folder that is there already, like the one that was added.
        Assert.Equal(
            [("another", false, null), ("library", true, null), ("locked", false, "import.library_path_not_readable"), ("media", true, null)],
            suggestions.Select(suggestion => (suggestion.Name, suggestion.Added, suggestion.Problem?.Code)));
        Directory.Delete(_lab.PathOf("locked"));
    }

    [Fact]
    public async Task Forgetting_a_folder_takes_its_titles_out_and_adding_it_again_finds_them_where_they_were()
    {
        var folder = await _lab.AddFolderAsync();
        await _lab.ScanAsync(folder);
        await _lab.AdoptEverythingAsync(folder);
        var before = await _lab.FileAsync(Copper);
        var disk = _lab.Media.Inventory();

        await _lab.WithAsync<LibraryRootService>(async roots => Assert.True((await roots.RemoveAsync(folder)).IsSuccess));
        // It is on its way out: nothing new starts in it, and asking twice is asking once.
        await _lab.WithAsync<LibraryScanService>(async scans => Assert.Equal(
            LibraryFolderErrors.RootBeingRemoved, (await scans.RequestAsync(folder, LibraryScanTrigger.Manual, requestedBy: null)).Error));
        await _lab.SettleAsync();

        Assert.Equal(disk, _lab.Media.Inventory());
        Assert.Empty(await _lab.FilesAsync(folder));
        Assert.Null(await _lab.WithAsync<LibraryFolderQuery, LibraryRootOverview?>(query => query.GetRootAsync(folder)));
        Assert.Equal(MediaAssetState.Removed, (await _lab.AssetAsync(before.AssetId)).State);

        folder = await _lab.AddFolderAsync();
        await _lab.ScanAsync(folder);
        await _lab.AdoptEverythingAsync(folder);

        // The same asset, so what people had watched of it is still theirs.
        var file = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Registered, before.AssetId, before.WorkId), (file.State, file.AssetId, file.WorkId));
        Assert.Equal(MediaAssetState.Active, (await _lab.AssetAsync(before.AssetId)).State);
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task A_folder_that_adopts_by_itself_does_so_from_its_second_scan_on_and_only_what_is_certain()
    {
        var folder = await _lab.AddFolderAsync(autoAdopt: true);

        // The first one is the preview, whatever the switch says.
        await _lab.ScanAsync(folder);
        Assert.Equal(LibraryFileState.Matched, (await _lab.FileAsync(Copper)).State);

        _lab.Films.Add("105", "Lantern Road", 1987);
        _lab.Films.Add("106", "Lantern Road", 1994);
        _lab.Media.Video("Lantern Road (1987).mkv");
        _lab.Media.Video("Lantern Road.mkv");
        var scan = await _lab.ScanAsync(folder);

        Assert.Equal(2, scan.Adopted);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync(Copper)).State);
        Assert.Equal(LibraryFileState.Registered, (await _lab.FileAsync("Lantern Road (1987).mkv")).State);
        Assert.Equal(LibraryFileState.NeedsReview, (await _lab.FileAsync("Lantern Road.mkv")).State);
        await _lab.AssertNothingWasAcquiredAsync();
    }

    private Task<Result<LibraryRoot>> AddAsync(string path) =>
        _lab.WithAsync<LibraryRootService, Result<LibraryRoot>>(roots => roots.AddAsync(name: null, path, autoAdopt: false));

    private async Task<string> RefusalAsync(string path)
    {
        var added = await AddAsync(path);
        Assert.True(added.IsFailure, $"{path} was accepted.");
        Assert.NotEmpty(added.Error.Message);
        return added.Error.Code;
    }
}
