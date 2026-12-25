using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// What an interrupted upgrade had set aside while the disk comes and goes, the recycle folder is emptied or
/// the library is moved: the only copy a title has always finds its way back.
/// </summary>
public sealed class InterruptedUpgradeTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_interrupted_upgrade");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", 720);
        await ScanAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    private string Away => _lab.PathOf("away");

    private void Unmount()
    {
        Directory.Move(_lab.Managed.Root, Away);
        Directory.CreateDirectory(_lab.Managed.Root);
    }

    private void Mount()
    {
        Directory.Delete(_lab.Managed.Root, recursive: true);
        Directory.Move(Away, _lab.Managed.Root);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_disk_leaves_during_the_landing(bool diskLeaves)
    {
        var done = false;
        _lab.BeforeFile = (name, _) =>
        {
            if (name == "HardlinkOrCopyAsync" && !done)
            {
                done = true;
                if (diskLeaves)
                {
                    Unmount();
                }

                throw new IOException("Input/output error");
            }
        };
        await _lab.FinishDownloadAsync(_film, $"again/{OldRelease}.mkv", 2160);
        _lab.BeforeFile = null;
        Assert.True(done);
        var underWay = await UnderWayAsync();
        if (diskLeaves)
        {
            Mount();
        }

        Directory.Delete(_lab.PathOf("staging"), recursive: true);
        Directory.CreateDirectory(_lab.PathOf("staging/other"));
        await _lab.RestartAsync();
        await RedriveAsync(20);
        await ScanAsync();
        Assert.True(File.Exists(_lab.Managed.PathOf(Old)),
            $"lost: under way after the run={underWay}, now={await UnderWayAsync()}, recycle={string.Join(',', _lab.SetAside())}, played={await _lab.PlayedForAsync(_film)}, jobs={await JobsAsync()}");
        Assert.Equal(Old, await _lab.PlayedForAsync(_film));
    }

    [Theory]
    [InlineData("Glance")]
    [InlineData("ComputeFingerprintAsync")]
    [InlineData("EnsureDirectoryAsync")]
    public async Task The_disk_leaves_while_it_is_put_back(string at)
    {
        var (_, from, to) = await CutShortAsync();
        var done = false;
        _lab.BeforeFile = (name, args) =>
        {
            if (name == at && !done && (at == "EnsureDirectoryAsync" || (string)args[0]! == to))
            {
                done = true;
                Unmount();
            }
        };
        await RedriveAsync(1);
        _lab.BeforeFile = null;
        Assert.True(done);
        var underWay = await UnderWayAsync();
        Mount();
        Directory.Delete(_lab.PathOf("staging"), recursive: true);
        Directory.CreateDirectory(_lab.PathOf("staging/other"));
        await _lab.RestartAsync();
        await RedriveAsync(20);
        Assert.True(File.Exists(from), $"lost: under way={underWay}, recycle={string.Join(',', _lab.SetAside())}, jobs={await JobsAsync()}");
    }

    [Fact]
    public async Task The_recycle_folder_is_emptied_after_a_restart()
    {
        _lab.RecycleRetentionDays = 7;
        var (_, from, to) = await CutShortAsync();
        _lab.Clock.Advance(TimeSpan.FromDays(8));
        await _lab.RestartAsync();
        await _lab.WithAsync<ICommandQueue>(q => q.EnqueueAsync(new PurgeRecycleCommand(), "purge"));
        await _lab.WithAsync<ICommandQueue>(q => q.EnqueueAsync(new RedriveDueImportsCommand(), "redrive"));
        await _lab.SettleAsync();
        await RedriveAsync(3);
        Assert.True(File.Exists(from) || File.Exists(to), "the only copy is deleted for good");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_recycle_folder_is_emptied_when_the_disk_is_back(bool isOver)
    {
        _lab.RecycleRetentionDays = 5;
        var (job, from, to) = await CutShortAsync();
        Unmount();
        await _lab.RestartAsync();
        await _lab.SettleAsync();
        if (isOver)
        {
            await _lab.WithAsync<ImportGoals>(g => g.StandDownAsync(job.IntentId, job.AttemptId, _lab.Clock.GetUtcNow()));
        }

        await RedriveAsync(18);
        Mount();
        _lab.Clock.Advance(TimeSpan.FromMinutes(1));
        await _lab.WithAsync<ICommandQueue>(q => q.EnqueueAsync(new PurgeRecycleCommand(), "purge"));
        await _lab.SettleAsync();
        File.Delete(job.SourcePath);
        await RedriveAsync(3);
        Assert.True(File.Exists(from) || File.Exists(to), $"the only copy is deleted for good; {await JobsAsync()}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_library_is_moved_before_the_restart(bool isOver)
    {
        var (job, _, _) = await CutShortAsync();
        if (isOver)
        {
            await _lab.WithAsync<ImportGoals>(g => g.StandDownAsync(job.IntentId, job.AttemptId, _lab.Clock.GetUtcNow()));
        }
        else
        {
            File.Delete(job.SourcePath);
        }

        var moved = _lab.PathOf("another disk");
        Directory.Move(_lab.Managed.Root, moved);
        await _lab.RestartAsync(moved);
        await RedriveAsync(20);
        await ScanAsync();
        Assert.True(File.Exists(Path.Combine(moved, Old)),
            $"under way={await UnderWayAsync()}, recycle={string.Join(',', Directory.GetFiles(moved, "*", SearchOption.AllDirectories))}, played={await _lab.PlayedForAsync(_film)}");
    }

    [Fact]
    public async Task A_put_back_that_always_fails_ends()
    {
        var (_, from, _) = await CutShortAsync();
        _lab.BeforeFile = (name, args) =>
        {
            if (name == "MoveAsync" && (string)args[1]! == from)
            {
                throw new IOException("no");
            }
        };
        await RedriveAsync(ImportJob.MaxDeferrals + 5);
        Assert.Contains("Unmatched", await JobsAsync());
        _lab.BeforeFile = null;
        await RedriveAsync(1);
        Assert.True(File.Exists(from));
    }

    [Fact]
    public async Task The_same_release_again_and_again_is_always_an_imports_own()
    {
        foreach (var height in new[] { 1080, 720, 1080, 720, 2160 })
        {
            _lab.Clock.Advance(TimeSpan.FromHours(1));
            await _lab.FinishDownloadAsync(_film, $"again{Uuid7.New():N}/{OldRelease}.mkv", height);
            Assert.Contains($"height={height}", await File.ReadAllTextAsync(_lab.Managed.PathOf(Old)));
        }

        Assert.Equal(5, _lab.SetAside().Count);
        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.False(File.Exists(_lab.Managed.PathOf(Old)));
    }

    private async Task<(ImportJob Job, string From, string To)> CutShortAsync()
    {
        var staged = new MediaTree(_lab.PathOf("staging")).Video($"again/{OldRelease}.mkv", height: 2160);
        var job = ImportJob.Create(Uuid7.New(), Uuid7.New(), Uuid7.New(), _film, _film, staged, _lab.Clock.GetUtcNow(), [_film]);
        await _lab.WithAsync<ImportDbContext>(async database =>
        {
            database.Jobs.Add(job);
            await database.SaveChangesAsync();
        });
        var from = _lab.Managed.PathOf(Old);
        var to = await _lab.WithAsync<LibraryOrganizer, string>(o => Task.FromResult(o.BuildRecyclePath(from, _lab.Clock.GetUtcNow())!));
        await _lab.WriteDownAsync(staged, FileOperationType.Recycle, from, to);
        await _lab.WithAsync<IImportFileSystem>(files => files.MoveAsync(from, to));
        return (job, from, to);
    }

    private Task<int> UnderWayAsync() => _lab.WithAsync<ImportDbContext, int>(d => d.OperationsUnderWay.CountAsync());

    private async Task<string> JobsAsync() => string.Join("; ", await _lab.WithAsync<ImportDbContext, List<string>>(async d =>
        [.. (await d.Jobs.AsNoTracking().OrderBy(j => j.CreatedAt).ToListAsync()).Select(j => $"{j.State}/{j.ReasonCode}/{j.Deferrals}")]));

    private async Task RedriveAsync(int times)
    {
        await _lab.SettleAsync();
        for (var i = 0; i < times; i++)
        {
            _lab.Clock.Advance(TimeSpan.FromHours(7));
            await _lab.WithAsync<ImportRecovery>(recovery => recovery.RedriveDueAsync());
            await _lab.SettleAsync();
        }
    }

    private async Task ScanAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
    }
}
