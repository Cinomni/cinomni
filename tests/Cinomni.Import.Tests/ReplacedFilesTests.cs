using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// A film replaced by one under another name, and everything that can go wrong while the old file is moved
/// to the recycle folder. Whatever it is, there are always both files, or the new one and the old one in the
/// recycle folder.
/// </summary>
public sealed class ReplacedFilesTests : IAsyncLifetime
{
    private const string OldFile = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewFile = "Copper.Sky.2011.1080p.BluRay.x264-GRP";

    private ImportScenario _scenario = null!;
    private Guid _film;
    private string _old = null!;

    public async Task InitializeAsync()
    {
        _scenario = await ImportScenario.CreateAsync("cinomni_test_import_replaced");
        _film = _scenario.Catalog.SeedMovie("Copper Sky");
        await _scenario.FinishAsync(await ArrivesAsync(OldFile));
        _old = Assert.Single(_scenario.Files.Linked).To;
    }

    public async Task DisposeAsync() => await _scenario.DisposeAsync();

    private FakeImportFileSystem Files => _scenario.Files;

    [Fact]
    public async Task A_process_that_stops_before_the_move_leaves_both_and_the_next_try_moves_it()
    {
        Files.BeforeMove = () => throw new InvalidOperationException("The process stopped.");
        var download = await ArrivesAsync(NewFile);
        await _scenario.FinishAsync(download);

        Assert.True(Files.FileExists(_old));
        Assert.True(Files.FileExists(New()));
        var planned = await RecyclingAsync(download);
        Assert.Equal((FileOperationState.Executing, false), (planned.State, planned.Verified));

        Files.BeforeMove = null;
        await TryAgainAsync();

        // The name says when it got there, and not when it was first meant to: that is what its age counts from.
        var (from, to) = Assert.Single(Files.Moved);
        var done = await RecyclingAsync(download);
        Assert.Equal((_old, done.ToPath), (from, to));
        Assert.NotEqual(planned.ToPath, done.ToPath);
        Assert.Equal(planned.RecycledAt + TimeSpan.FromHours(1), done.RecycledAt);
        Assert.StartsWith($"{done.RecycledAt:yyyyMMddHHmmss}-", Path.GetFileName(done.ToPath), StringComparison.Ordinal);
        Assert.True(Files.FileExists(New()));
        Assert.True(done.Verified);
    }

    [Fact]
    public async Task A_file_that_is_swapped_just_before_the_move_stays()
    {
        var download = await ArrivesAsync(NewFile);
        await RegisterOnlyAsync(download);
        var reads = 0;
        Files.AfterFingerprint = path =>
        {
            if (path == _old && ++reads == 1)
            {
                Files.SeedFile(_old, 5_555, "somebody's own", FakeImportFileSystem.LongAgo.AddDays(400));
            }
        };

        await _scenario.DrainAsync();
        await TryAgainAsync();

        Assert.Empty(Files.Moved);
        Assert.Equal(5_555, Files.GetSize(_old));
    }

    [Fact]
    public async Task A_process_that_stops_after_the_move_finds_it_done()
    {
        Files.AfterMove = () => throw new InvalidOperationException("The process stopped.");
        var download = await ArrivesAsync(NewFile);
        await _scenario.FinishAsync(download);

        Assert.True(Files.FileExists(New()));
        Assert.True(Files.FileExists(Assert.Single(Files.Moved).To));
        Assert.False((await RecyclingAsync(download)).Verified);

        Files.AfterMove = null;
        await TryAgainAsync();

        Assert.Single(Files.Moved);
        Assert.Equal((FileOperationState.Verified, true), await StateOfAsync(download));
    }

    [Fact]
    public async Task A_disk_that_refuses_the_move_is_asked_again_later()
    {
        Files.BeforeMove = () => throw new UnauthorizedAccessException("The recycle folder cannot be written to.");
        var download = await ArrivesAsync(NewFile);
        await _scenario.FinishAsync(download);

        Assert.True(Files.FileExists(_old));
        Assert.Equal((FileOperationState.Failed, false), await StateOfAsync(download));
        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);

        Files.BeforeMove = null;
        await TryAgainAsync();

        Assert.Single(Files.Moved);
        Assert.Equal((FileOperationState.Verified, true), await StateOfAsync(download));
    }

    [Fact]
    public async Task A_name_in_the_recycle_folder_that_was_taken_meanwhile_is_not_written_over()
    {
        var download = await ArrivesAsync(NewFile);
        await RegisterOnlyAsync(download);
        var taken = $"{ImportScenario.LibraryRoot}/.recycle/{_scenario.Clock.Now:yyyyMMddHHmmss}-{Path.GetFileName(_old)}";
        Files.SeedFile(taken, 77);

        await _scenario.DrainAsync();

        Assert.Equal(77, Files.GetSize(taken));
        var moved = Assert.Single(Files.Moved);
        Assert.NotEqual(taken, moved.To);
        Assert.Equal((moved.To, true), ((await RecyclingAsync(download)).ToPath, (await RecyclingAsync(download)).Verified));
    }

    [Fact]
    public async Task A_library_that_goes_away_before_the_move_is_waited_for()
    {
        await RegisterOnlyAsync(await ArrivesAsync(NewFile));
        Files.RootIsAccessible = false;

        await _scenario.DrainAsync();
        Assert.Empty(Files.Moved);

        Files.RootIsAccessible = true;
        await TryAgainAsync();
        Assert.Equal(_old, Assert.Single(Files.Moved).From);
    }

    [Fact]
    public async Task The_old_file_stays_when_the_new_one_is_not_there_any_more()
    {
        await RegisterOnlyAsync(await ArrivesAsync(NewFile));
        await Files.DeleteAsync(New());

        await _scenario.DrainAsync();
        await TryAgainAsync();

        Assert.Empty(Files.Moved);
        Assert.True(Files.FileExists(_old));
    }

    [Fact]
    public async Task A_file_that_has_just_landed_under_the_old_name_is_not_taken_for_the_old_one()
    {
        var second = await ArrivesAsync(NewFile);
        await RegisterOnlyAsync(second);
        // The same name again. It sets the old file aside itself, and Library has not heard of it yet.
        await _scenario.InScopeAsync(services => services.GetRequiredService<IImportProcessor>().ProcessCompletedDownloadAsync(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), _film, Guid.NewGuid(), Seed(OldFile, "again", size: 9000)));
        Assert.Equal(9000, Files.GetSize(_old));
        var moved = Assert.Single(Files.Moved);

        var asset = Assert.Single((await _scenario.JobAsync(second)).Matches).AssetId;
        Assert.True((await _scenario.InScopeAsync(services => services.GetRequiredService<ReplacedFiles>().RecycleAsync(asset))).IsSuccess);

        Assert.Equal(moved, Assert.Single(Files.Moved));
        Assert.Equal(9000, Files.GetSize(_old));
    }

    [Fact]
    public async Task Hearing_of_it_twice_moves_nothing_else()
    {
        var download = await ArrivesAsync(NewFile);
        await _scenario.FinishAsync(download);
        Assert.Single(Files.Moved);

        var asset = Assert.Single((await _scenario.JobAsync(download)).Matches).AssetId;
        await _scenario.DeliverAsync(new MediaAssetRegistered(asset, _film, Guid.NewGuid(), 1, [_film]));
        await _scenario.InScopeAsync(services => services.GetRequiredService<ReplacedFiles>().RecycleAsync(asset));
        await _scenario.DrainAsync();

        Assert.Single(Files.Moved);
        Assert.Equal((FileOperationState.Verified, true), await StateOfAsync(download));
    }

    private async Task<ArrivedDownload> ArrivesAsync(string name) => await _scenario.GoalAsync(_film, Seed(name));

    /// <summary>Puts a release where downloads finish. Two of the same name have their own folder and content.</summary>
    private string Seed(string name, string? folder = null, long size = ImportScenario.FileSize)
    {
        var content = $"{ImportScenario.StagingRoot}/{folder ?? name}";
        Files.SeedContent(content, new ImportFileEntry($"{content}/{name}.mkv", size));
        return content;
    }

    /// <summary>The import and what follows, up to the point where the old file would be moved.</summary>
    private async Task RegisterOnlyAsync(ArrivedDownload download)
    {
        await _scenario.DeliverAsync(_scenario.Completed(download));
        for (var step = 0; step < 2; step++)
        {
            await _scenario.RunCommandsAsync();
            await _scenario.RelayAsync();
        }

        Assert.Equal(1, await _scenario.CommandsAsync("import.recycle-replaced-files") - 1);
        Assert.Empty(Files.Moved);
    }

    private async Task TryAgainAsync()
    {
        _scenario.Clock.Now += TimeSpan.FromHours(1);
        await _scenario.DrainAsync();
    }

    private string New() => Files.Linked[^1].To;

    private async Task<FileOperation> RecyclingAsync(ArrivedDownload download) =>
        Assert.Single((await _scenario.JobAsync(download)).Operations, operation => operation.Type == FileOperationType.Recycle);

    private async Task<(FileOperationState State, bool Verified)> StateOfAsync(ArrivedDownload download)
    {
        var operation = await RecyclingAsync(download);
        return (operation.State, operation.Verified);
    }
}
