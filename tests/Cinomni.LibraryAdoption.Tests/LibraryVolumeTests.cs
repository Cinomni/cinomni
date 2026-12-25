using Cinomni.Import.Application;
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
/// The disk of the library goes away and leaves an empty folder at its path, or another disk. Nothing is
/// written there, with or without titles left on record, before and after a restart, and what waited lands once
/// when the disk is back.
/// </summary>
public sealed class LibraryVolumeTests : IAsyncLifetime
{
    private const string Copper = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Paper = "Paper.Harbor.2003.1080p.BluRay.x264-GRP";
    private const string Mark = ".cinomni-library";

    private LibraryLab _lab = null!;
    private Guid _copper;
    private Guid _paper;

    private string Library => _lab.Managed.Root;

    private string Unmounted => _lab.PathOf("the disk without its mount");

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_volume");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Films.Add("101", "Paper Harbor", 2003);
        _copper = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        _paper = await _lab.AddFilmAsync("101", "Paper Harbor", 2003);
        Directory.CreateDirectory(Library);
        await _lab.RestartAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task An_empty_library_that_was_never_used_takes_the_first_import()
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");

        Assert.Equal($"{Copper}/{Copper}.mkv", await _lab.PlayedForAsync(_copper));
        Assert.True(File.Exists(Path.Combine(Library, Mark)));
    }

    [Theory]
    [InlineData("with its title", false)]
    [InlineData("with its title", true)]
    [InlineData("with no title left", false)]
    [InlineData("with no title left", true)]
    [InlineData("never imported to", false)]
    [InlineData("never imported to", true)]
    public async Task Nothing_is_written_while_its_disk_is_away_and_what_waited_lands_once_when_it_is_back(string library, bool isRestarted)
    {
        if (library != "never imported to")
        {
            await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        }

        if (library == "with no title left")
        {
            await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
            Assert.DoesNotContain(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        }

        Unmount();
        if (isRestarted)
        {
            await _lab.RestartAsync();
        }

        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");
        await RedriveAsync(times: 3);

        var job = await JobOfAsync(_paper);
        Assert.Equal((ImportJobState.Pending, ImportReasons.LibraryNotRecognised), (job.State, job.ReasonCode));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Library));

        Mount();
        if (isRestarted)
        {
            await _lab.RestartAsync();
        }

        await RedriveAsync(times: 3);

        Assert.Equal(ImportJobState.Registered, (await JobOfAsync(_paper)).State);
        Assert.Equal($"{Paper}/{Paper}.mkv", await _lab.PlayedForAsync(_paper));
        Assert.Single(await _lab.AssetsAsync(), asset => asset.WorkId == _paper);
        Assert.Single(Directory.GetFiles(Library, "*Paper*.mkv", SearchOption.AllDirectories));
        Assert.Empty(_lab.SetAside());
    }

    [Fact]
    public async Task Another_disk_at_its_path_is_not_the_library()
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        Unmount();
        await File.WriteAllTextAsync(Path.Combine(Library, Mark), "another library\n0198c0de-0000-7000-8000-000000000001\n");
        await File.WriteAllTextAsync(Path.Combine(Library, "somebody's file"), "theirs");
        var before = Photograph();

        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);

        Assert.Equal(ImportReasons.LibraryNotRecognised, (await JobOfAsync(_paper)).ReasonCode);
        Assert.Equal(before, Photograph());
    }

    [Fact]
    public async Task A_new_disk_is_the_library_once_an_administrator_says_so_and_the_old_one_is_not_any_more()
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Unmount();
        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");

        await _lab.ConfirmLibraryAsync();
        await RedriveAsync(times: 1);

        Assert.Equal($"{Paper}/{Paper}.mkv", await _lab.PlayedForAsync(_paper));

        // The old disk, mounted again over the new one, holds nothing of what is on record now.
        Directory.Move(Library, _lab.PathOf("the new disk"));
        Directory.Move(Unmounted, Library);
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        Assert.Equal(1, (await _lab.AssetsAsync()).Count(asset => asset.State == MediaAssetState.Active));
        Assert.DoesNotContain(Directory.GetFiles(Library, "*.mkv", SearchOption.AllDirectories), file => !file.Contains(".recycle", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mark_that_somebody_deleted_is_put_back_only_where_the_files_are(bool hasFiles)
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        if (!hasFiles)
        {
            await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        }

        File.Delete(Path.Combine(Library, Mark));
        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");

        Assert.Equal(hasFiles, File.Exists(Path.Combine(Library, Mark)));
        Assert.Equal(hasFiles ? ImportJobState.Registered : ImportJobState.Pending, (await JobOfAsync(_paper)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_installation_of_an_earlier_version_that_is_upgraded_without_its_disk_writes_nothing(bool hasFiles)
    {
        // Such a version left no mark, on the disk or on record.
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        if (!hasFiles)
        {
            await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        }

        File.Delete(Path.Combine(Library, Mark));
        await _lab.WithAsync<ImportDbContext>(database => database.LibraryRoots.ExecuteUpdateAsync(set => set.SetProperty(root => root.MarkId, (Guid?)null)));
        Unmount();
        await _lab.RestartAsync();

        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");

        Assert.Equal(ImportReasons.LibraryNotRecognised, (await JobOfAsync(_paper)).ReasonCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Library));

        Mount();
        if (!hasFiles)
        {
            // Nothing in it says whose it is.
            await _lab.ConfirmLibraryAsync();
        }

        await RedriveAsync(times: 2);
        Assert.Equal(ImportJobState.Registered, (await JobOfAsync(_paper)).State);
        Assert.True(File.Exists(Path.Combine(Library, Mark)));
    }

    [Fact]
    public async Task What_a_late_import_replaces_is_kept_as_long_as_the_setting_says_from_that_moment_on()
    {
        _lab.RecycleRetentionDays = 7;
        await _lab.RestartAsync();
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        Unmount();
        await _lab.FinishDownloadAsync(_copper, $"{Copper.Replace("1080p", "2160p", StringComparison.Ordinal)}.mkv", height: 2160);

        // Less than the week after which an import that waits is given up, and as long as files are kept.
        _lab.Clock.Advance(TimeSpan.FromDays(6.9));
        Mount();
        await RedriveAsync(times: 2);
        var replaced = Assert.Single(_lab.SetAside());

        _lab.Clock.Advance(TimeSpan.FromDays(6.5));
        await RunAsync(new PurgeRecycleCommand());
        Assert.Equal(replaced, Assert.Single(_lab.SetAside()));

        _lab.Clock.Advance(TimeSpan.FromDays(1));
        await RunAsync(new PurgeRecycleCommand());
        Assert.Empty(_lab.SetAside());
    }

    /// <summary>
    /// The usual way to move to a new disk: everything a wildcard matches, which is not the mark, and then the
    /// disk is mounted over the old folder.
    /// </summary>
    [Fact]
    public async Task A_mark_left_under_the_mount_point_does_not_speak_for_the_library_that_moved_out()
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        var disk = Directory.CreateDirectory(_lab.PathOf("a new disk")).FullName;
        Directory.Move(Path.Combine(Library, Copper), Path.Combine(disk, Copper));
        Directory.Move(Library, _lab.PathOf("mount point"));
        Directory.Move(disk, Library);
        await _lab.RestartAsync();
        Assert.Null(await ProblemAsync());
        Assert.True(File.Exists(Path.Combine(Library, Mark)));

        Directory.Move(Library, disk);
        Directory.Move(_lab.PathOf("mount point"), Library);
        await _lab.RestartAsync();
        await _lab.FinishDownloadAsync(_paper, $"{Paper}.mkv");
        await RedriveAsync(times: 2);

        Assert.Equal(ImportReasons.LibraryNotRecognised, await ProblemAsync());
        Assert.Equal([Mark], Directory.EnumerateFileSystemEntries(Library).Select(Path.GetFileName));
    }

    [Fact]
    public async Task An_installation_that_never_imported_anything_makes_its_library_folder_again()
    {
        Directory.Move(Library, _lab.PathOf("old data"));

        Assert.True(await _lab.WithAsync<ManagedLibrary, bool>(library => library.IsClearAsync()));
    }

    [Fact]
    public async Task One_that_has_does_not()
    {
        await _lab.FinishDownloadAsync(_copper, $"{Copper}.mkv");
        await _lab.RemoveWorkAsync(_copper, deleteFiles: true);
        Directory.Move(Library, Unmounted);

        Assert.False(await _lab.WithAsync<ManagedLibrary, bool>(library => library.IsClearAsync()));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private Task<string?> ProblemAsync() =>
        _lab.WithAsync<IManagedLibrary, string?>(async library => (await library.FindProblemAsync())?.Code);

    private void Unmount()
    {
        Directory.Move(Library, Unmounted);
        Directory.CreateDirectory(Library);
    }

    private void Mount()
    {
        Directory.Delete(Library);
        Directory.Move(Unmounted, Library);
    }

    private List<string> Photograph() =>
        [.. Directory.EnumerateFiles(Library, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file => $"{file}: {File.ReadAllText(file)}")];

    private Task<ImportJob> JobOfAsync(Guid workId) =>
        _lab.WithAsync<ImportDbContext, ImportJob>(database =>
            database.Jobs.AsNoTracking().OrderByDescending(job => job.CreatedAt).FirstAsync(job => job.WorkId == workId));

    private async Task RedriveAsync(int times)
    {
        for (var time = 0; time < times; time++)
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(10));
            await RunAsync(new RedriveDueImportsCommand());
        }
    }

    private async Task RunAsync<T>(T command)
        where T : Kernel.Messaging.ICommand
    {
        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(command, idempotencyKey: $"test:{Uuid7.New()}"));
        await _lab.SettleAsync();
    }
}
