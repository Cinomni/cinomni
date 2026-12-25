using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A film whose file was gone is downloaded again, and the process ends when the new file is in its place and
/// nobody has written that down. The next start finds the file, tells the library, and the film plays.
/// </summary>
public sealed class InterruptedLandingTests : IAsyncLifetime
{
    private const string Release = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Other = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string Copper = $"{Release}/{Release}.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_interrupted_landing");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("Copper Sky", 2011, "103");
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    public static TheoryData<string, string, bool> Interruptions()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var news in new[] { "nobody noticed", "not told yet", "told and not applied yet", "known to be missing" })
        {
            foreach (var download in new[] { "the same release", "the same name with another content", "another release" })
            {
                data.Add(download, news, false);
                data.Add(download, news, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task A_film_that_had_lost_its_file_plays_after_the_start(string download, string news, bool isScannedFirst)
    {
        await _lab.FinishDownloadAsync(_film, $"{Release}.mkv");
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        _lab.Managed.Delete(Copper);
        await FindOutAsync(news);
        var landed = await LandWithoutWritingItDownAsync(download);

        await _lab.RestartAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        if (isScannedFirst)
        {
            await ScanUnheardAsync();
        }

        await _lab.SettleAsync();

        Assert.Equal(landed, await _lab.PlayedForAsync(_film));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        Assert.Empty(_lab.SetAside());
        Assert.Single(Directory.GetFiles(_lab.Managed.Root, "*.mkv", SearchOption.AllDirectories));
        await _lab.AssertNothingBrokeAsync(hasImported: true);

        // Nothing is left for a later scan or start to correct.
        await _lab.RestartAsync();
        await _lab.ScanAsync(_managed);
        Assert.Equal(landed, await _lab.PlayedForAsync(_film));
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    // -- helpers ----------------------------------------------------------------------------------

    private async Task FindOutAsync(string news)
    {
        switch (news)
        {
            case "nobody noticed":
                return;
            case "not told yet":
                await ScanUnheardAsync();
                break;
            case "told and not applied yet":
                await ScanUnheardAsync();
                await _lab.WithAsync<OutboxRelay, int>(relay => relay.ProcessBatchAsync());
                break;
            case "known to be missing":
                await _lab.ScanAsync(_managed);
                Assert.Equal(MediaAssetState.Missing, Assert.Single(await _lab.AssetsAsync()).State);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(news), news, null);
        }

        Assert.Equal(LibraryFileState.Missing, (await _lab.FileAsync(Copper)).State);
    }

    /// <summary>A scan whose findings nobody has been told about.</summary>
    private async Task ScanUnheardAsync()
    {
        await _lab.RequestScanAsync(_managed);
        while (await _lab.ScanStepAsync())
        {
        }
    }

    /// <summary>
    /// What an import leaves behind when the process ends after the file is in its place and before that is
    /// saved: only what it was about to do. Returns where the file is.
    /// </summary>
    private async Task<string> LandWithoutWritingItDownAsync(string download)
    {
        var (name, height) = download switch
        {
            "the same release" => (Release, 1080),
            "the same name with another content" => (Release, 2160),
            _ => (Other, 2160),
        };
        var staged = new MediaTree(_lab.PathOf("staging")).Video($"{name}.mkv", height: height);
        await _lab.WithAsync<ImportDbContext>(async database =>
        {
            database.Jobs.Add(ImportJob.Create(
                Uuid7.New(), Uuid7.New(), Uuid7.New(), _film, _film, staged, _lab.Clock.GetUtcNow(), [_film]));
            await database.SaveChangesAsync();
        });
        var landed = $"{name}/{name}.mkv";
        Directory.CreateDirectory(Path.GetDirectoryName(_lab.Managed.PathOf(landed))!);
        await _lab.WriteDownAsync(staged, FileOperationType.Hardlink, staged, _lab.Managed.PathOf(landed));
        await _lab.WithAsync<IImportFileSystem>(files =>
            files.HardlinkOrCopyAsync(staged, _lab.Managed.PathOf(landed), _ => true, mustBeNew: true, CancellationToken.None));
        return landed;
    }
}
