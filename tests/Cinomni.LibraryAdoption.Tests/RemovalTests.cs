using Cinomni.Catalog.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Removing a title together with its files deletes the files Cinomni imported for it, however late it gets
/// to them, and no other: not one that another title plays by then, nor one that became somebody's.
/// </summary>
public sealed class RemovalTests : IAsyncLifetime
{
    private const string Release = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Copper = $"{Release}/{Release}.mkv";
    private const string Subtitle = $"{Release}/{Release}.en.srt";
    private const string Better = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string DeleteFiles = "import.delete-work-files";

    /// <summary>Longer than any wait between two attempts of a command.</summary>
    private static readonly TimeSpan NextAttempt = TimeSpan.FromHours(1);

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _copper;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_removal");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _managed = await _lab.ManagedFolderAsync();
        _copper = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.FinishDownloadAsync(_copper, $"{Release}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(IsThere(Copper));

        // A title that came back by itself would be the first thing to notice.
        await _lab.WithAsync<LibraryRootService>(async roots =>
            Assert.True((await roots.UpdateAsync(_managed, name: null, enabled: null, autoAdopt: true)).IsSuccess));
    }

    public async Task DisposeAsync()
    {
        _lab.Managed.SetWritable(true);
        await _lab.DisposeAsync();
    }

    // -- a file another title plays ---------------------------------------------------------------

    [Fact]
    public async Task A_file_that_was_given_to_another_title_is_not_deleted_with_the_wrong_one()
    {
        await _lab.ScanAsync(_managed);
        _lab.Managed.Write(Subtitle, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        await _lab.ActAsync(ToLanternRoad, Copper);
        var before = _lab.Managed.Inventory();

        // The download goes with the title, and the library's file is a name of its own for the same bytes.
        File.Delete(Path.Combine(_lab.PathOf("staging"), $"{Release}.mkv"));
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.Equal(before.Count, _lab.Managed.Inventory().Count);
        Assert.StartsWith("video", await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper)), StringComparison.Ordinal);
        await AssertLanternRoadPlaysItAsync();
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    [Fact]
    public async Task A_deletion_repeated_from_needs_attention_spares_what_another_title_plays()
    {
        await _lab.ScanAsync(_managed);
        await _lab.ActAsync(ToLanternRoad, Copper);
        var allow = await RefuseAsync("a library in conflict");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        await SpendEveryAttemptAsync();
        Assert.Equal(CommandState.Failed, (await DeletionAsync()).State);

        await allow();
        await RepeatDeletionAsync();

        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
        Assert.True(IsThere(Copper));
        await AssertLanternRoadPlaysItAsync();
    }

    [Fact]
    public async Task What_is_known_about_another_titles_file_outlasts_its_absence()
    {
        await _lab.ScanAsync(_managed);
        await _lab.ActAsync(ToLanternRoad, Copper);
        var known = await _lab.FileAsync(Copper);
        var elsewhere = _lab.PathOf("elsewhere");
        File.Move(_lab.Managed.PathOf(Copper), elsewhere);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
        Assert.Equal((known.Id, true), ((await _lab.FileAsync(Copper)).Id, known.MatchLocked));
        File.Move(elsewhere, _lab.Managed.PathOf(Copper));
        await _lab.ScanAsync(_managed);
        await AssertLanternRoadPlaysItAsync();
    }

    [Fact]
    public async Task A_correction_the_library_has_not_heard_of_yet_counts()
    {
        await _lab.ScanAsync(_managed);
        var file = await _lab.FileAsync(Copper);
        await _lab.WithAsync<LibraryFileActions>(async actions => Assert.True((await ToLanternRoad(actions, [file.Id])).IsSuccess));
        await AskForRemovalAsync();

        // Everything else runs before the worker that gives the file to its new title.
        await _lab.DrainAsync();
        Assert.True(IsThere(Copper));

        await _lab.SettleAsync();
        await AssertLanternRoadPlaysItAsync();
    }

    [Fact]
    public async Task A_deletion_waits_for_a_correction_that_is_being_saved()
    {
        await _lab.ScanAsync(_managed);
        var id = (await _lab.FileAsync(Copper)).Id;
        var isChanged = new TaskCompletionSource();
        var mayCommit = new TaskCompletionSource();
        var correction = _lab.WithAsync<IServiceProvider>(services => services.GetRequiredService<IUnitOfWork>().ExecuteAsync(async token =>
        {
            var database = services.GetRequiredService<ImportDbContext>();
            var file = await database.LibraryFiles.SingleAsync(candidate => candidate.Id == id, token);
            file.Assign(new LibraryTarget(LibraryFileKind.Movie, "Lantern Road", 1987, "tmdb", "105"), season: null, episodes: []);
            file.Accept(takesOver: false, _lab.Clock.GetUtcNow());
            await database.SaveChangesAsync(token);
            isChanged.SetResult();
            await mayCommit.Task;
        }));
        await isChanged.Task;

        var deletion = _lab.WithAsync<WorkFileRemoval, Result>(removal => removal.RemoveAsync(_copper));
        var first = await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.True(IsThere(Copper));
        Assert.NotSame(deletion, first);

        mayCommit.SetResult();
        await correction;
        Assert.True((await deletion).IsSuccess);
        Assert.True(IsThere(Copper));
    }

    // -- the files an upgrade replaced ------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_file_an_upgrade_left_under_another_name_goes_with_its_title(bool scannedBefore, bool scannedAfter)
    {
        await ScanIfAsync(scannedBefore);
        await UpgradeLeavingTheOldFileAsync();
        await ScanIfAsync(scannedAfter);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.False(IsThere(Copper));
        Assert.False(IsThere($"{Better}/{Better}.mkv"));
        await AssertTheTitleStaysAwayAsync();
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    [Fact]
    public async Task A_file_an_upgrade_left_that_another_title_plays_stays()
    {
        await _lab.ScanAsync(_managed);
        await UpgradeLeavingTheOldFileAsync();
        await _lab.ScanAsync(_managed);
        await _lab.ActAsync(ToLanternRoad, Copper);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.False(IsThere($"{Better}/{Better}.mkv"));
        Assert.True(IsThere(Copper));
        await AssertLanternRoadPlaysItAsync();
    }

    [Fact]
    public async Task A_file_that_was_renamed_by_hand_goes_with_its_title_once_a_scan_has_met_it()
    {
        const string Renamed = "Copper Sky (2011)/Copper Sky (2011).mkv";
        await _lab.ScanAsync(_managed);
        _lab.Managed.Move(Copper, Renamed);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        Assert.Equal(Renamed, await _lab.PlayedForAsync(_copper));

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.False(IsThere(Renamed));
        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
    }

    [Fact]
    public async Task A_file_that_could_not_be_set_aside_yet_goes_with_its_title()
    {
        // Something else has the name of the recycle folder, so the move is tried again and again.
        _lab.Managed.Write(".recycle", "in the way");
        await _lab.FinishDownloadAsync(_copper, $"{Better}.mkv", height: 2160);
        Assert.True(IsThere(Copper));

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        _lab.Managed.Delete(".recycle");
        for (var hour = 0; hour < 6; hour++)
        {
            _lab.Clock.Advance(NextAttempt);
            await _lab.SettleAsync();
        }

        await _lab.ScanAsync(_managed);
        Assert.False(IsThere(Copper));
        Assert.Empty(await _lab.FilesAsync(_managed));
        await AssertTheTitleStaysAwayAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_import_goes_with_its_title_although_another_copy_was_chosen_over_it(bool scannedAfter)
    {
        const string Own = "Copper Sky (2011)/Copper Sky (2011) 2160p.mkv";
        await _lab.ScanAsync(_managed);
        _lab.Managed.Video(Own, height: 2160);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        await _lab.ActAsync((actions, ids) => actions.UseCopyAsync(ids.Single()), Own);
        Assert.Equal(Own, await _lab.PlayedForAsync(_copper));
        await ScanIfAsync(scannedAfter);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.False(IsThere(Copper));
        Assert.True(IsThere(Own));
        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
    }

    [Fact]
    public async Task The_copy_in_the_recycle_folder_is_the_households_to_empty()
    {
        await _lab.FinishDownloadAsync(_copper, $"again/{Release}.mkv", height: 2160);
        var recycled = Assert.Single(Directory.GetFiles(_lab.Managed.PathOf(".recycle"), "*.mkv", SearchOption.AllDirectories));

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.False(IsThere(Copper));
        Assert.True(File.Exists(recycled));
    }

    // -- a deletion that was refused --------------------------------------------------------------

    [Theory]
    [InlineData("a library in conflict", true)]
    [InlineData("a library in conflict", false)]
    [InlineData("a disk that is read-only", true)]
    [InlineData("a disk that is read-only", false)]
    [InlineData("a disk that is not mounted", true)]
    [InlineData("a disk that is not mounted", false)]
    [InlineData("a folder that is not there", true)]
    public async Task A_deletion_that_was_refused_is_carried_out_later_whatever_scans_ran_meanwhile(string by, bool scannedBefore)
    {
        await ScanIfAsync(scannedBefore);
        var allow = await RefuseAsync(by);

        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        await _lab.ScanAsync(_managed);
        Assert.NotEqual(CommandState.Completed, (await DeletionAsync()).State);
        await allow();
        Assert.True(IsThere(Copper));
        await _lab.ScanAsync(_managed);
        await AssertTheTitleStaysAwayAsync();
        _lab.Clock.Advance(NextAttempt);
        await _lab.SettleAsync();

        Assert.False(IsThere(Copper));
        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
        Assert.Empty(await _lab.FilesAsync(_managed));
        await _lab.ScanAsync(_managed);
        await AssertTheTitleStaysAwayAsync();
    }

    [Fact]
    public async Task A_deletion_that_goes_on_being_refused_is_never_taken_for_done()
    {
        await _lab.ScanAsync(_managed);
        var allow = await RefuseAsync("a disk that is not mounted");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        await SpendEveryAttemptAsync();
        var deletion = await DeletionAsync();
        Assert.Equal(CommandState.Failed, deletion.State);
        Assert.Contains("mounted", deletion.Error, StringComparison.Ordinal);

        await allow();
        await _lab.ScanAsync(_managed);
        await RepeatDeletionAsync();

        Assert.False(IsThere(Copper));
        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_put_in_the_place_of_one_that_was_to_be_deleted_stays(bool scannedAfter)
    {
        await _lab.ScanAsync(_managed);
        var allow = await RefuseAsync("a disk that is read-only");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        await allow();
        _lab.Managed.ReplaceByHand(Copper);
        await ScanIfAsync(scannedAfter);
        var before = _lab.Managed.Inventory();

        _lab.Clock.Advance(NextAttempt);
        await _lab.SettleAsync();

        Assert.Equal(before, _lab.Managed.Inventory());
        Assert.Equal(CommandState.Completed, (await DeletionAsync()).State);
        await _lab.ScanAsync(_managed);
        Assert.Equal(LibraryFileOrigin.Adopted, (await _lab.FileAsync(Copper)).Origin);
    }

    [Fact]
    public async Task A_file_that_was_taken_back_before_it_could_be_deleted_stays()
    {
        await _lab.ScanAsync(_managed);
        var allow = await RefuseAsync("a disk that is read-only");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        var file = await _lab.FileAsync(Copper);
        Assert.Equal(
            (LibraryFileState.Ignored, LibraryReasons.WorkRemoved, LibraryFileOrigin.Imported), (file.State, file.Reason, file.Origin));

        await _lab.ActAsync((actions, ids) => actions.RestoreAsync(ids), Copper);
        await _lab.AdoptEverythingAsync(_managed);
        await allow();
        _lab.Clock.Advance(NextAttempt);
        await _lab.SettleAsync();

        Assert.True(IsThere(Copper));
        var work = Assert.Single(await _lab.WorksAsync());
        var asset = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        Assert.Equal((work.Id, _lab.Managed.PathOf(Copper)), (asset.WorkId, asset.CurrentVersion!.FullPath));

        // It is still a file Cinomni imported, and goes when its title is removed again.
        await _lab.RemoveWorkAsync(work.Id, deleteFiles: true);
        Assert.False(IsThere(Copper));
    }

    [Fact]
    public async Task A_title_removed_without_its_files_does_not_come_back_with_the_first_scan()
    {
        await _lab.RemoveWorkAsync(_copper, deleteFiles: false);

        await _lab.ScanAsync(_managed);

        await AssertTheTitleStaysAwayAsync();
        Assert.True(IsThere(Copper));
        var file = await _lab.FileAsync(Copper);
        Assert.Equal(
            (LibraryFileState.Ignored, LibraryReasons.WorkRemoved, LibraryFileOrigin.Imported), (file.State, file.Reason, file.Origin));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private bool IsThere(string relativePath) => File.Exists(_lab.Managed.PathOf(relativePath));

    private Task ScanIfAsync(bool condition) => condition ? _lab.ScanAsync(_managed) : Task.CompletedTask;

    private static Task<Result<LibraryActionResult>> ToLanternRoad(LibraryFileActions actions, IReadOnlyCollection<Guid> ids) =>
        actions.AssignAsync(ids, new LibraryAssignment(LibraryFileKind.Movie, Provider: "tmdb", ExternalId: "105"), adopt: true);

    private async Task AssertLanternRoadPlaysItAsync()
    {
        var work = Assert.Single(await _lab.WorksAsync(), work => work.Title == "Lantern Road");
        var asset = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        Assert.Equal((work.Id, _lab.Managed.PathOf(Copper)), (asset.WorkId, asset.CurrentVersion!.FullPath));
        var file = await _lab.FileAsync(Copper);
        Assert.Equal((LibraryFileState.Registered, asset.Id), (file.State, file.AssetId));
    }

    private async Task AssertTheTitleStaysAwayAsync()
    {
        Assert.Empty(await _lab.WorksAsync());
        Assert.DoesNotContain(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
    }

    /// <summary>
    /// A better copy lands under a name of its own. An installation that was upgraded from an earlier
    /// version has old copies that were left where they were.
    /// </summary>
    private async Task UpgradeLeavingTheOldFileAsync()
    {
        await _lab.ImportLeavingTheOldFileAsync(Copper, () => _lab.FinishDownloadAsync(_copper, $"{Better}.mkv", height: 2160));
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(IsThere(Copper));
    }

    private async Task AskForRemovalAsync() => await _lab.WithAsync<ICatalogCommands>(async catalog =>
        Assert.True((await catalog.RemoveWorkAsync(new WorkId(_copper), deleteFiles: true)).IsSuccess));

    /// <summary>Makes deleting impossible in one of the ways it can be, and returns what puts it right.</summary>
    private async Task<Func<Task>> RefuseAsync(string by)
    {
        var library = _lab.Managed.Root;
        var unplugged = _lab.PathOf("unplugged");
        switch (by)
        {
            case "a library in conflict":
                await _lab.AddFolderAsync();
                await _lab.RestartAsync(_lab.Media.Root);
                return () => _lab.RestartAsync(library);
            case "a disk that is read-only":
                _lab.Managed.SetWritable(false);
                return () =>
                {
                    _lab.Managed.SetWritable(true);
                    return Task.CompletedTask;
                };
            case "a disk that is not mounted":
                Directory.Move(library, unplugged);
                Directory.CreateDirectory(library);
                return () =>
                {
                    Directory.Delete(library);
                    Directory.Move(unplugged, library);
                    return Task.CompletedTask;
                };
            case "a folder that is not there":
                Directory.Move(library, unplugged);
                return () =>
                {
                    Directory.Move(unplugged, library);
                    return Task.CompletedTask;
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(by), by, null);
        }
    }

    private Task<QueuedCommand> DeletionAsync() => _lab.WithAsync<OperationsDbContext, QueuedCommand>(database =>
        database.Commands.AsNoTracking().SingleAsync(command => command.CommandType == DeleteFiles));

    private async Task SpendEveryAttemptAsync()
    {
        for (var attempt = 0; attempt < CommandRetryPolicy.Patient.MaxAttempts; attempt++)
        {
            _lab.Clock.Advance(NextAttempt);
            await _lab.DrainAsync();
        }
    }

    private async Task RepeatDeletionAsync()
    {
        var id = (await DeletionAsync()).Id;
        await _lab.WithAsync<FailedCommandRetry>(async retry => Assert.True((await retry.RetryAsync(id, actorId: null)).IsSuccess));
        await _lab.SettleAsync();
    }
}
