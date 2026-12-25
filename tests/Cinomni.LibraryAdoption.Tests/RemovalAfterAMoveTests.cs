using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The library was moved, the way the guide says. Its files are the same ones in another place, whether a scan
/// has been there or not, and a folder that is only adopted from then on is not Cinomni's to delete from.
/// </summary>
public sealed class RemovalAfterAMoveTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";

    private LibraryLab _lab = null!;
    private MediaTree _moved = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_removal_moved");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("103", "Copper Sky", 2011);

        // Something that stays, or an emptied library would look like a disk that is not mounted.
        var other = await _lab.AddFilmAsync("105", "Lantern Road", 1987);
        await _lab.FinishDownloadAsync(other, "Lantern.Road.1987.1080p.BluRay.x264-GRP.mkv");
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Every_file_of_the_title_goes_from_the_new_folder(bool isScannedBefore, bool isScannedAfter)
    {
        await ImportTwoVersionsAsync();
        await ScanIfAsync(isScannedBefore);
        await MoveTheLibraryAsync();
        await ScanIfAsync(isScannedAfter);

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.False(File.Exists(_moved.PathOf(New)), "The file that played is still there.");
        Assert.False(File.Exists(_moved.PathOf(Old)), "The older copy is still there.");
        Assert.Equal((CommandState.Completed, 1), await DeletionAsync());
        await ScanAsync();
        Assert.Equal(["Lantern Road"], (await _lab.WorksAsync()).Select(work => work.Title));
        Assert.Single(await _lab.FilesAsync(_managed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_took_the_place_of_a_file_in_the_new_folder_stays(bool isScannedBefore)
    {
        await ImportTwoVersionsAsync();
        await ScanIfAsync(isScannedBefore);
        await MoveTheLibraryAsync();
        _moved.ReplaceByHand(New);
        _moved.ReplaceByHand(Old);

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.True(File.Exists(_moved.PathOf(New)));
        Assert.True(File.Exists(_moved.PathOf(Old)));
        Assert.Equal((CommandState.Completed, 1), await DeletionAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_replaced_by_hand_after_the_move_is_not_set_aside_for_an_upgrade(bool isScannedBefore)
    {
        await ImportAsync(NewRelease);
        await ScanIfAsync(isScannedBefore);
        await MoveTheLibraryAsync();
        _moved.ReplaceByHand(New);

        await ImportAsync($"again/{NewRelease}", height: 2160);

        Assert.Contains("the household's own copy", await File.ReadAllTextAsync(_moved.PathOf(New)), StringComparison.Ordinal);
        Assert.False(Directory.Exists(_moved.PathOf(".recycle")));
    }

    [Fact]
    public async Task A_file_that_was_left_out_before_the_move_stays()
    {
        await ImportAsync(NewRelease);
        await ScanAsync();
        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), New);
        await MoveTheLibraryAsync();

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.True(File.Exists(_moved.PathOf(New)));
        Assert.Equal((CommandState.Completed, 1), await DeletionAsync());
    }

    [Fact]
    public async Task What_no_scan_had_met_before_the_move_is_known_for_what_it_was()
    {
        await ImportTwoVersionsAsync();
        await MoveTheLibraryAsync();

        await ScanAsync();

        var older = await _lab.FileAsync(Old);
        Assert.Equal(
            (LibraryFileState.Duplicate, LibraryReasons.Replaced, LibraryFileOrigin.Imported, _film),
            (older.State, older.Reason, older.Origin, older.WorkId));
        var played = await _lab.FileAsync(New);
        Assert.Equal((LibraryFileState.Registered, LibraryFileOrigin.Imported), (played.State, played.Origin));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_in_a_folder_that_is_only_adopted_now_is_kept_and_that_is_no_failure(bool isScanned)
    {
        await ImportAsync(NewRelease);
        await ScanAsync();
        var before = _lab.Managed.Inventory();
        Directory.CreateDirectory(_lab.PathOf("another disk"));
        _moved = new MediaTree(_lab.PathOf("another disk"));
        _moved.Video("Paper Harbor (2003)/Paper Harbor (2003).mkv");
        await _lab.RestartAsync(_moved.Root);
        await _lab.ConfirmLibraryAsync();
        var adopted = await _lab.WithAsync<Import.Application.LibraryFolders.LibraryRootService, Kernel.Results.Result<LibraryRoot>>(
            roots => roots.AddAsync("The old library", _lab.Managed.Root, autoAdopt: false));
        Assert.True(adopted.IsSuccess);
        if (isScanned)
        {
            await ScanAsync(adopted.Value.Id);
        }

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.Equal((CommandState.Completed, 1), await DeletionAsync());
        Assert.Equal(before, _lab.Managed.Inventory());
    }

    [Fact]
    public async Task A_file_that_is_still_in_the_folder_the_library_was_in_is_not_taken_for_deleted()
    {
        await ImportAsync(NewRelease);
        _moved = new MediaTree(_lab.PathOf("another disk"));
        _moved.Video("Paper Harbor (2003)/Paper Harbor (2003).mkv");
        await _lab.RestartAsync(_moved.Root);

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);

        Assert.True(File.Exists(_lab.Managed.PathOf(New)));
        Assert.NotEqual(CommandState.Completed, (await DeletionAsync()).State);
    }

    // -- helpers ----------------------------------------------------------------------------------

    private async Task ImportAsync(string release, int height = 1080)
    {
        await _lab.FinishDownloadAsync(_film, $"{release}.mkv", height);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    /// <summary>The one that plays and an older one, which earlier versions left where it was.</summary>
    private async Task ImportTwoVersionsAsync()
    {
        await ImportAsync(OldRelease, height: 720);
        await _lab.ImportLeavingTheOldFileAsync(Old, () => ImportAsync(NewRelease));
        Assert.True(File.Exists(_lab.Managed.PathOf(Old)));
        Assert.True(File.Exists(_lab.Managed.PathOf(New)));
    }

    private async Task MoveTheLibraryAsync()
    {
        var library = _lab.PathOf("another disk");
        Directory.Move(_lab.Managed.Root, library);
        _moved = new MediaTree(library);
        await _lab.RestartAsync(library);
    }

    private Task ScanIfAsync(bool condition) => condition ? ScanAsync() : Task.CompletedTask;

    private Task ScanAsync() => ScanAsync(_managed);

    private async Task ScanAsync(Guid folder)
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(folder)).State);
    }

    private async Task<(string State, int Attempts)> DeletionAsync()
    {
        var command = await _lab.WithAsync<OperationsDbContext, QueuedCommand>(database =>
            database.Commands.AsNoTracking().SingleAsync(command => command.CommandType == "import.delete-work-files"));
        return (command.State, command.Attempts);
    }
}
