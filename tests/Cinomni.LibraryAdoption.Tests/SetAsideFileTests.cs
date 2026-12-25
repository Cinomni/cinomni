using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The file of a title while a better one takes over: it is never lost when that is cut short, and once
/// somebody has taken it out of the recycle folder it is theirs, whatever names it had meanwhile.
/// </summary>
public sealed class SetAsideFileTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";
    private const string Renamed = "Copper Sky/Copper Sky.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_set_aside");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    /// <summary>The process ends between setting the older copy aside and landing the better one.</summary>
    [Theory]
    [InlineData("it lands")]
    [InlineData("its goal is over")]
    [InlineData("its goal is over while the disk is away")]
    [InlineData("its download is gone")]
    [InlineData("its download is no video")]
    public async Task What_was_set_aside_for_a_file_that_never_lands_is_put_back(string then)
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", 720);
        await ScanAsync();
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

        var away = _lab.PathOf("away");
        switch (then)
        {
            case "its download is gone":
                File.Delete(staged);
                break;
            case "its download is no video":
                await File.WriteAllTextAsync(staged, new string('x', 500));
                break;
            case "its goal is over":
                await StandDownAsync(job);
                break;
            case "its goal is over while the disk is away":
                Directory.Move(_lab.Managed.Root, away);
                Directory.CreateDirectory(_lab.Managed.Root);
                await StandDownAsync(job);
                await RedriveAsync(times: 2);
                Directory.Delete(_lab.Managed.Root, recursive: true);
                Directory.Move(away, _lab.Managed.Root);
                break;
        }

        await _lab.RestartAsync();
        await RedriveAsync(times: 20);
        await ScanAsync();

        Assert.Equal(Old, await _lab.PlayedForAsync(_film));
        Assert.Contains(then == "it lands" ? "height=2160" : "height=720", await File.ReadAllTextAsync(from), StringComparison.Ordinal);
        Assert.Equal(then == "it lands" ? 1 : 0, _lab.SetAside().Count);
        Assert.False(await _lab.WithAsync<ImportDbContext, bool>(database => database.OperationsUnderWay.AnyAsync()));

        if (then != "it lands")
        {
            // It is still what an import landed, so it goes with its title.
            await _lab.RemoveWorkAsync(_film, deleteFiles: true);
            Assert.False(File.Exists(from));
        }
    }

    private Task StandDownAsync(ImportJob job) =>
        _lab.WithAsync<ImportGoals>(goals => goals.StandDownAsync(job.IntentId, job.AttemptId, _lab.Clock.GetUtcNow()));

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

    /// <summary>Renamed, upgraded and so set aside from its new name, then taken out of the recycle folder.</summary>
    [Theory]
    [InlineData(Renamed, false, false)]
    [InlineData(Renamed, true, true)]
    [InlineData(Old, false, false)]
    [InlineData(Old, false, true)]
    [InlineData(Old, true, true)]
    [InlineData("Keep/My Copper Sky.mkv", false, true)]
    [InlineData("Keep/My Copper Sky.mkv", true, true)]
    public async Task A_file_put_back_after_a_rename_is_the_households(string where, bool isScannedBefore, bool isScannedAfter)
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", 720);
        await ScanAsync();
        _lab.Managed.Move(Old, Renamed);
        await ScanAsync();
        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");
        var recycled = Assert.Single(_lab.SetAside());
        if (isScannedBefore)
        {
            await ScanAsync();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_lab.Managed.PathOf(where))!);
        File.Move(recycled, _lab.Managed.PathOf(where));
        if (isScannedAfter)
        {
            await ScanAsync();
        }

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.True(File.Exists(_lab.Managed.PathOf(where)), "Somebody put it back, and it was deleted for good with the title.");
    }

    /// <summary>Renamed to the very name the better version lands under, which sets it aside to make room.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task So_is_one_put_back_over_the_upgrade_that_took_its_new_name(bool isScannedBefore, bool isScannedAfter)
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", 720);
        await ScanAsync();
        _lab.Managed.Move(Old, New);
        await ScanAsync();
        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");
        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        var recycled = Assert.Single(_lab.SetAside());
        if (isScannedBefore)
        {
            await ScanAsync();
        }

        File.Move(recycled, _lab.Managed.PathOf(New), overwrite: true);
        if (isScannedAfter)
        {
            await ScanAsync();
        }

        await _lab.RemoveWorkAsync(_film, deleteFiles: true);
        Assert.True(File.Exists(_lab.Managed.PathOf(New)), "Somebody put it back, and it was deleted for good with the title.");
    }

    [Fact]
    public async Task Neither_is_set_aside_again_by_the_next_upgrade()
    {
        await _lab.FinishDownloadAsync(_film, $"{OldRelease}.mkv", 720);
        await ScanAsync();
        _lab.Managed.Move(Old, Renamed);
        await ScanAsync();
        await _lab.FinishDownloadAsync(_film, $"{NewRelease}.mkv");
        File.Move(Assert.Single(_lab.SetAside()), _lab.Managed.PathOf(Old));
        await _lab.FinishDownloadAsync(_film, $"again/{OldRelease}.mkv", 2160);
        Assert.Contains("height=720", await File.ReadAllTextAsync(_lab.Managed.PathOf(Old)), StringComparison.Ordinal);
    }

    private async Task ScanAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
    }
}
