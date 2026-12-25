using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The library Cinomni writes to comes from the configuration, and somebody can point it at a folder that
/// was adopted, at one inside it or at one that holds it. Then nothing is written anywhere until it is put
/// right, and everything goes on by itself afterwards.
/// </summary>
public sealed class ConfiguredLibraryTests : IAsyncLifetime
{
    private const string Copper = "Copper Sky (2011)/Copper Sky (2011).mkv";
    private const string Lantern = "Kids/Lantern Road (1987).mkv";
    private const string Release = "Paper.Harbor.2003.1080p.WEB.x264-GRP";
    private const string Conflict = "import.library_conflict";

    private LibraryLab _lab = null!;
    private Guid _folder;
    private IReadOnlyList<string> _before = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_configured");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("105", "Lantern Road", 1987);
        _lab.Films.Add("107", "Paper Harbor", 2003);
        _lab.Media.Video(Copper);
        _lab.Media.Video(Lantern);

        // A name file servers use for a bin of their own, with something old enough to be emptied.
        _lab.Media.Video(".recycle/20200101000000-Old Film.mkv");
        _folder = await _lab.AddFolderAsync();
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        _before = Photograph();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    /// <summary>Every way of naming a folder that is, holds or lies inside the one that was adopted.</summary>
    public static TheoryData<string> Overlaps() =>
    [
        "the folder itself", "with a trailing separator", "a folder in it", "a new folder in it", "the folder that holds it",
        "through ..", "a link to it", "below a link to it", "a link to a folder in it", "below a link to what holds it", "the root of the disk",
    ];

    [Theory]
    [MemberData(nameof(Overlaps))]
    public async Task A_library_configured_over_an_adopted_folder_is_not_taken_and_nothing_is_written(string configured)
    {
        await _lab.RestartAsync(Configured(configured));
        var job = await DownloadAsync();

        Assert.Equal(_before, Photograph());
        Assert.Equal(_lab.Managed.Root, await RecordedLibraryAsync());
        Assert.Equal((ImportJobState.Pending, Conflict), (job.State, job.ReasonCode));
        Assert.DoesNotContain(_lab.Managed.Inventory(), entry => !entry.Contains(".cinomni-library", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_that_only_begins_with_the_same_letters_is_another_folder()
    {
        var library = _lab.Media.Root + "-new";
        Directory.CreateDirectory(library);

        await _lab.RestartAsync(library);
        await _lab.ConfirmLibraryAsync();
        var job = await DownloadAsync();

        Assert.Equal(ImportJobState.Registered, job.State);
        Assert.StartsWith(library + Path.DirectorySeparatorChar, job.TargetPath, StringComparison.Ordinal);
        Assert.Equal(library, await RecordedLibraryAsync());
        Assert.Equal(_before, Photograph());
    }

    [Theory]
    [InlineData("the folder itself")]
    [InlineData("a new folder in it")]
    [InlineData("the folder that holds it")]
    public async Task An_adopted_folder_that_is_not_mounted_is_still_kept_clear(string configured)
    {
        var library = Configured(configured);
        Directory.Move(_lab.Media.Root, _lab.PathOf("unplugged"));

        await _lab.RestartAsync(library);
        var job = await DownloadAsync();

        Assert.Equal((ImportJobState.Pending, Conflict), (job.State, job.ReasonCode));
        Assert.False(Directory.Exists(_lab.Media.Root));

        // It comes back, and nothing was put in its place meanwhile.
        Directory.Move(_lab.PathOf("unplugged"), _lab.Media.Root);
        Assert.Equal(_before, Photograph());
    }

    [Fact]
    public async Task What_waited_lands_by_itself_once_the_configuration_is_corrected()
    {
        await _lab.RestartAsync(_lab.Media.PathOf("new"));
        var job = await DownloadAsync();

        // However long it takes somebody to notice.
        for (var day = 0; day < 20; day++)
        {
            _lab.Clock.Advance(TimeSpan.FromDays(1));
            await RedriveAsync();
        }

        await _lab.RestartAsync();
        await RedriveAsync();
        job = await JobAsync(job.Id);
        Assert.Equal((ImportJobState.Pending, Conflict, 0), (job.State, job.ReasonCode, job.RecoveryAttempts));

        var library = _lab.PathOf("corrected");
        Directory.CreateDirectory(library);
        await _lab.RestartAsync(library);
        await RedriveAsync();

        job = await JobAsync(job.Id);
        Assert.Equal(ImportJobState.Registered, job.State);
        Assert.StartsWith(library + Path.DirectorySeparatorChar, job.TargetPath, StringComparison.Ordinal);
        Assert.True(File.Exists(job.TargetPath));
        Assert.Equal(library, await RecordedLibraryAsync());
        Assert.Equal(_before, Photograph());
    }

    [Fact]
    public async Task What_waited_lands_by_itself_once_the_adopted_folder_is_forgotten()
    {
        await _lab.RestartAsync(_lab.Media.PathOf("new"));
        var job = await DownloadAsync();
        Assert.Equal(Conflict, job.ReasonCode);

        await _lab.WithAsync<LibraryRootService>(async roots => Assert.True((await roots.RemoveAsync(_folder)).IsSuccess));
        await _lab.SettleAsync();
        Assert.Equal(_before, Photograph());

        Directory.CreateDirectory(_lab.Media.PathOf("new"));
        await _lab.ConfirmLibraryAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await RedriveAsync();

        job = await JobAsync(job.Id);
        Assert.Equal(ImportJobState.Registered, job.State);
        Assert.Equal(_lab.Media.PathOf("new"), await RecordedLibraryAsync());
    }

    [Fact]
    public async Task The_bin_of_an_adopted_folder_is_not_emptied()
    {
        _lab.RecycleRetentionDays = 30;
        await _lab.RestartAsync(_lab.Media.Root);

        await RunAsync(new PurgeRecycleCommand());

        Assert.Equal(_before, Photograph());
    }

    [Fact]
    public async Task What_was_imported_is_neither_renamed_nor_deleted_while_the_library_is_in_doubt()
    {
        var job = await DownloadAsync();
        var asset = Assert.Single(await _lab.AssetsAsync(), asset => asset.Id == job.AssetId);
        var library = _lab.Managed.Inventory();

        await _lab.RestartAsync(_lab.PathOf(string.Empty));
        await RunAsync(new RepairLibraryPathsCommand(Uuid7.New()));
        await _lab.RemoveWorkAsync(asset.WorkId, deleteFiles: true);

        Assert.Equal(_before, Photograph());
        Assert.Equal(library, _lab.Managed.Inventory());

        // It was asked for, so it is done once Cinomni knows again which library is its own.
        await _lab.RestartAsync(_lab.Managed.Root);
        _lab.Clock.Advance(TimeSpan.FromHours(1));
        await _lab.SettleAsync();
        Assert.False(File.Exists(job.TargetPath));
        Assert.Equal(_before, Photograph());
    }

    [Theory]
    [InlineData("the folder itself")]
    [InlineData("a folder in it")]
    public async Task What_was_adopted_stays_in_the_library_whatever_the_configuration_says(string configured)
    {
        var known = await _lab.FilesAsync(_folder);

        await _lab.RestartAsync(Configured(configured));
        await _lab.ScanAsync(_folder);

        Assert.Equal(
            known.Select(file => (file.Id, file.AssetId, file.RelativePath, file.State)),
            (await _lab.FilesAsync(_folder)).Select(file => (file.Id, file.AssetId, file.RelativePath, file.State)));
        Assert.All(await _lab.AssetsAsync(), asset => Assert.Equal(MediaAssetState.Active, asset.State));
        Assert.Equal(_before, Photograph());
    }

    [Fact]
    public async Task A_library_that_was_moved_with_its_files_is_still_the_same_library()
    {
        var job = await DownloadAsync();
        var managed = await _lab.ManagedFolderAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(managed);
        var file = Assert.Single(await _lab.FilesAsync(managed));

        var library = _lab.PathOf("another disk");
        Directory.Move(_lab.Managed.Root, library);
        await _lab.RestartAsync(library);
        await _lab.ScanAsync(managed);

        var moved = Assert.Single(await _lab.FilesAsync(managed));
        Assert.Equal((file.Id, file.AssetId, file.RelativePath, LibraryFileState.Registered), (moved.Id, moved.AssetId, moved.RelativePath, moved.State));
        var asset = await _lab.AssetAsync(job.AssetId!.Value);
        Assert.Equal(
            (MediaAssetState.Active, Path.Combine(library, file.RelativePath), MediaFileOrigin.Imported),
            (asset.State, asset.CurrentVersion!.FullPath, asset.CurrentVersion.Origin));
        Assert.Equal(_before, Photograph());
    }

    [Fact]
    public async Task A_library_that_was_copied_plays_the_old_files_until_they_are_gone_and_can_move_back()
    {
        var job = await DownloadAsync();
        var managed = await _lab.ManagedFolderAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(managed);
        var name = Assert.Single(await _lab.FilesAsync(managed)).RelativePath;
        var library = _lab.PathOf("another disk");
        var (before, after) = (Path.Combine(_lab.Managed.Root, name), Path.Combine(library, name));

        // With the old one still there.
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Copy(before, after);
        await _lab.RestartAsync(library);
        await _lab.ScanAsync(managed);
        Assert.Equal(before, await PlayedFromAsync(job));

        File.Move(before, _lab.PathOf("kept elsewhere"));
        await _lab.ScanAsync(managed);
        Assert.Equal(after, await PlayedFromAsync(job));

        // Once corrected there is nothing more to say about it.
        var settled = await _lab.AssetAsync(job.AssetId!.Value);
        await _lab.ScanAsync(managed);
        Assert.Equal(settled.FileRevision, (await _lab.AssetAsync(job.AssetId!.Value)).FileRevision);

        File.Move(after, before);
        await _lab.RestartAsync(_lab.Managed.Root);
        await _lab.ScanAsync(managed);
        Assert.Equal(before, await PlayedFromAsync(job));
    }

    [Fact]
    public async Task A_library_that_was_copied_without_its_dates_plays_from_there_and_its_files_are_the_households()
    {
        var job = await DownloadAsync();
        var managed = await _lab.ManagedFolderAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(managed);
        var name = Assert.Single(await _lab.FilesAsync(managed)).RelativePath;
        var library = _lab.PathOf("another disk");
        var copy = Path.Combine(library, name);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(Path.Combine(_lab.Managed.Root, name), copy);
        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-3));

        await _lab.RestartAsync(library);
        await _lab.ScanAsync(managed);

        // Nothing proves that it is still what was imported, so no upgrade and no removal of its title takes it.
        Assert.Equal(copy, await PlayedFromAsync(job));
        Assert.Equal(LibraryFileOrigin.Adopted, Assert.Single(await _lab.FilesAsync(managed)).Origin);
    }

    [Fact]
    public async Task A_library_nothing_was_imported_to_yet_can_be_another_empty_folder_without_asking()
    {
        Directory.CreateDirectory(_lab.Managed.Root);
        await _lab.RestartAsync();
        var library = _lab.PathOf("another disk");
        Directory.CreateDirectory(library);

        await _lab.RestartAsync(library);
        var job = await DownloadAsync();

        Assert.Equal(ImportJobState.Registered, job.State);
        Assert.StartsWith(library, job.TargetPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_was_imported_since_the_last_scan_moves_with_the_library_too()
    {
        var job = await DownloadAsync();
        var library = _lab.PathOf("another disk");
        Directory.Move(_lab.Managed.Root, library);
        await _lab.RestartAsync(library);
        var managed = await _lab.ManagedFolderAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(managed);

        var file = Assert.Single(await _lab.FilesAsync(managed));
        Assert.Equal((LibraryFileState.Registered, job.AssetId, LibraryFileOrigin.Imported), (file.State, file.AssetId, file.Origin));
        Assert.Equal(Path.Combine(library, file.RelativePath), await PlayedFromAsync(job));
    }

    [Fact]
    public async Task A_folder_adopted_while_another_process_takes_it_for_its_library_ends_as_one_of_the_two()
    {
        for (var round = 0; round < 25; round++)
        {
            var folder = _lab.PathOf($"shared {round}");
            var library = Path.Combine(folder, "library");
            Directory.CreateDirectory(library);
            await using var other = _lab.BuildAnother(library);
            using var start = new Barrier(2);

            var added = Task.Run(async () =>
            {
                start.SignalAndWait();
                return await _lab.WithAsync<LibraryRootService, Result<LibraryRoot>>(roots => roots.AddAsync(null, folder, autoAdopt: false));
            });
            var recorded = Task.Run(async () =>
            {
                await using var scope = other.CreateAsyncScope();
                var roots = scope.ServiceProvider.GetRequiredService<LibraryRootService>();
                start.SignalAndWait();
                await roots.EnsureManagedAsync();
            });
            await Task.WhenAll(added, recorded);

            var isLibrary = await RecordedLibraryAsync() == library;
            Assert.True(isLibrary != (await added).IsSuccess, $"Round {round}: library {isLibrary}, adopted {(await added).IsSuccess}.");
        }
    }

    [Fact]
    public async Task A_library_that_is_adopted_elsewhere_while_an_import_is_under_way_gets_nothing()
    {
        // Another process with a library of its own, whose administrator adopts this one's.
        var elsewhere = _lab.PathOf("elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(_lab.Managed.Root);
        await using var other = _lab.BuildAnother(elsewhere);
        _lab.Probe.OnProbe = _ => Task.Run(async () =>
        {
            await using var scope = other.CreateAsyncScope();
            var roots = scope.ServiceProvider.GetRequiredService<LibraryRootService>();
            Assert.True((await roots.ConfirmManagedAsync(Uuid7.New())).IsSuccess);
            Assert.True((await roots.AddAsync(null, _lab.Managed.Root, autoAdopt: false)).IsSuccess);
        }).GetAwaiter().GetResult();

        var job = await DownloadAsync();

        Assert.Equal((ImportJobState.Pending, Conflict), (job.State, job.ReasonCode));
        Assert.DoesNotContain(_lab.Managed.Inventory(), entry => !entry.Contains(".cinomni-library", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_processes_with_different_libraries_do_not_both_write()
    {
        var elsewhere = _lab.PathOf("elsewhere");
        Directory.CreateDirectory(elsewhere);
        await using var other = _lab.BuildAnother(elsewhere);
        await using var scope = other.CreateAsyncScope();
        Assert.True((await scope.ServiceProvider.GetRequiredService<LibraryRootService>().ConfirmManagedAsync(Uuid7.New())).IsSuccess);

        Assert.Null(await scope.ServiceProvider.GetRequiredService<Import.Application.IManagedLibrary>().FindProblemAsync());
        var job = await DownloadAsync();
        Assert.Equal((ImportJobState.Pending, Conflict), (job.State, job.ReasonCode));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private async Task<string> PlayedFromAsync(ImportJob job)
    {
        var asset = await _lab.AssetAsync(job.AssetId!.Value);
        Assert.Equal(MediaAssetState.Active, asset.State);
        return asset.CurrentVersion!.FullPath;
    }

    /// <summary>The folder that was adopted, its own date included.</summary>
    private IReadOnlyList<string> Photograph() =>
        [$"{Directory.GetLastWriteTimeUtc(_lab.Media.Root).Ticks}", .. _lab.Media.Inventory()];

    private string Configured(string how)
    {
        switch (how)
        {
            case "the folder itself":
                return _lab.Media.Root;
            case "with a trailing separator":
                return _lab.Media.Root + "/";
            case "a folder in it":
                return _lab.Media.PathOf("Kids");
            case "a new folder in it":
                return _lab.Media.PathOf("new/library");
            case "the folder that holds it":
                return Path.GetDirectoryName(_lab.Media.Root)!;
            case "through ..":
                return _lab.Managed.PathOf("../media/./new");
            case "a link to it":
                return Link(_lab.Media.Root);
            case "below a link to it":
                return Path.Combine(Link(_lab.Media.Root), "new", "library");
            case "a link to a folder in it":
                return Link(_lab.Media.PathOf("Kids"));
            case "below a link to what holds it":
                return Path.Combine(Link(Path.GetDirectoryName(_lab.Media.Root)!), "media", "new");
            case "the root of the disk":
                return "/";
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, "No such way.");
        }

        string Link(string target)
        {
            var link = _lab.PathOf("a link");
            Directory.CreateSymbolicLink(link, target);
            return link;
        }
    }

    private async Task<ImportJob> DownloadAsync()
    {
        var added = await _lab.WithAsync<Catalog.Contracts.ICatalogCommands, Result<Catalog.Contracts.WorkId>>(catalog =>
            catalog.AddMovieAsync("Paper Harbor", 2003, [new Catalog.Contracts.ExternalId(Catalog.Contracts.MetadataProvider.Tmdb, "107")], monitored: false));
        await _lab.SettleAsync();
        await _lab.FinishDownloadAsync(added.Value.Value, $"{Release}.mkv");
        return await _lab.WithAsync<ImportDbContext, ImportJob>(database => database.Jobs.AsNoTracking().SingleAsync());
    }

    private Task<ImportJob> JobAsync(Guid id) =>
        _lab.WithAsync<ImportDbContext, ImportJob>(database => database.Jobs.AsNoTracking().SingleAsync(job => job.Id == id));

    private Task RedriveAsync() => RunAsync(new RedriveDueImportsCommand());

    private async Task RunAsync<T>(T command)
        where T : Kernel.Messaging.ICommand
    {
        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(command, idempotencyKey: $"test:{Uuid7.New()}"));
        await _lab.SettleAsync();
    }

    private Task<string> RecordedLibraryAsync() =>
        _lab.WithAsync<ImportDbContext, string>(database => database.LibraryRoots.AsNoTracking()
            .Where(root => root.Kind == LibraryRootKind.Managed).Select(root => root.Path).SingleAsync());
}
