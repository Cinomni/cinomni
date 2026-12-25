using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// Whose the file is that stands where an import lands, when a run was cut short or somebody else was there
/// at the same moment, and how old the copy is that it sets aside.
/// </summary>
public sealed class LandingOwnershipTests : IAsyncLifetime
{
    private const string Release = "Copper.Sky.2011.1080p.WEB.x264-GRP";

    private ImportScenario _scenario = null!;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _scenario = await ImportScenario.CreateAsync("cinomni_test_import_ownership");
        _film = _scenario.Catalog.SeedMovie("Copper Sky");
    }

    public async Task DisposeAsync() => await _scenario.DisposeAsync();

    private FakeImportFileSystem Files => _scenario.Files;

    [Fact]
    public async Task An_import_cut_short_after_landing_finds_its_own_file_and_leaves_the_recycle_folder_alone()
    {
        var target = await FirstCopyAsync();
        var better = await ArrivesAsync("better", size: 9000);
        Files.AfterLink = _ => throw new InvalidOperationException("The process stopped.");
        await _scenario.FinishAsync(better);
        var setAside = Assert.Single(Files.Moved);
        var recycledAt = _scenario.Clock.Now;

        Files.AfterLink = null;
        await TryAgainAsync();

        // Landed once and set aside once, and the record says when that was and not when it was found out.
        Assert.Equal(setAside, Assert.Single(Files.Moved));
        Assert.Equal(9000, Files.GetSize(target));
        Assert.Equal(ImportScenario.FileSize, Files.GetSize(setAside.To));
        var job = await _scenario.JobAsync(better);
        Assert.Equal(ImportJobState.Registered, job.State);
        var recycled = Assert.Single(job.Operations, operation => operation.Type == FileOperationType.Recycle);
        Assert.Equal((setAside.To, true), (recycled.ToPath, recycled.Verified));
        Assert.Equal(recycledAt, recycled.RecycledAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, await UnderWayAsync());
    }

    [Theory]
    [InlineData(ImportScenario.FileSize)]
    [InlineData(777)]
    public async Task A_file_somebody_puts_there_at_the_last_moment_is_neither_replaced_nor_taken_back(long size)
    {
        string? target = null;
        Files.BeforeLink = path =>
        {
            Files.BeforeLink = null;
            target = path;
            Files.SeedFile(path, size, "somebody's own");
        };
        var download = await ArrivesAsync("first");

        await _scenario.FinishAsync(download);
        await _scenario.PassAsync(TimeSpan.FromHours(1));

        Assert.Equal(size, Files.GetSize(target!));
        Assert.Empty(Files.Moved);
        Assert.DoesNotContain(target, Files.Deleted);
        var job = await _scenario.JobAsync(download);
        Assert.DoesNotContain(job.Matches, match => match.State == ImportFileMatchState.Registered && match.TargetPath == target);
    }

    [Fact]
    public async Task What_an_import_waited_weeks_to_replace_is_as_old_in_the_recycle_folder_as_the_move()
    {
        await FirstCopyAsync();
        var better = await ArrivesAsync("better", size: 9000);
        Files.EmptyRoots.Add(ImportScenario.LibraryRoot);
        await _scenario.FinishAsync(better);
        await _scenario.PassAsync(TimeSpan.FromDays(45));
        Assert.Empty(Files.Moved);

        Files.EmptyRoots.Clear();
        await _scenario.PassAsync(TimeSpan.FromHours(1));

        // The import was opened 45 days ago. With that on it, a folder kept for 30 days would lose it at once.
        var moved = Assert.Single(Files.Moved);
        Assert.StartsWith($"{_scenario.Clock.Now:yyyyMMddHHmmss}-", Path.GetFileName(moved.To), StringComparison.Ordinal);
        var recycled = Assert.Single((await _scenario.JobAsync(better)).Operations, operation => operation.Type == FileOperationType.Recycle);
        Assert.Equal(_scenario.Clock.Now, recycled.RecycledAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    private async Task<string> FirstCopyAsync()
    {
        await _scenario.FinishAsync(await ArrivesAsync("first"));
        return Assert.Single(Files.Linked).To;
    }

    /// <summary>A download of the same file name each time, so that all of them land in one place.</summary>
    private async Task<ArrivedDownload> ArrivesAsync(string folder, long size = ImportScenario.FileSize)
    {
        var content = $"{ImportScenario.StagingRoot}/{folder}";
        Files.SeedContent(content, new ImportFileEntry($"{content}/{Release}.mkv", size));
        return await _scenario.GoalAsync(_film, content);
    }

    private async Task TryAgainAsync()
    {
        _scenario.Clock.Now += TimeSpan.FromHours(1);
        await _scenario.DrainAsync();
    }

    private Task<int> UnderWayAsync() => _scenario.InScopeAsync(services =>
        services.GetRequiredService<ImportDbContext>().OperationsUnderWay.CountAsync());
}
