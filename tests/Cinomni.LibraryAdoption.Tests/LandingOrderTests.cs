using System.Globalization;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Two versions of one title land within seconds, and the library hears of the first one last: its delivery
/// failed once and was tried again. What landed last plays all the same, and the one it replaced is what goes
/// to the recycle folder.
/// </summary>
public sealed class LandingOrderTests : IAsyncLifetime
{
    private const string OldRelease = "Copper.Sky.2011.720p.WEB.x264-OLD";
    private const string NewRelease = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Old = $"{OldRelease}/{OldRelease}.mkv";
    private const string New = $"{NewRelease}/{NewRelease}.mkv";
    private const string First = "Harbour Watch (2014)/Season 01/Harbour Watch - S01E01 - Part 1.mkv";
    private const string Both = "Harbour Watch (2014)/Season 01/Harbour Watch - S01E01-E02 - Part 1.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _film;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_landing_order");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("202", "Harbour Watch", 2014, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
        _film = await _lab.AddFilmAsync("Copper Sky", 2011, "103");
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_later_landing_plays_whichever_the_library_hears_of_first(bool isFirstHeardOfLast)
    {
        await LandAsync(_film, [_film], $"{OldRelease}.mkv", height: 720);
        await LandAsync(_film, [_film], $"{NewRelease}.mkv", height: 1080);

        await DeliverAsync(isFirstHeardOfLast);

        await AssertTheNewOnePlaysAsync();
        await _lab.RestartAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
        await _lab.ScanAsync(_managed);
        await AssertTheNewOnePlaysAsync();
        await _lab.AssertNothingBrokeAsync(hasImported: true);

        async Task AssertTheNewOnePlaysAsync()
        {
            Assert.Equal(New, await _lab.PlayedForAsync(_film));
            Assert.False(File.Exists(_lab.Managed.PathOf(Old)));
            Assert.Equal(720, await HeightOfAsync(Assert.Single(_lab.SetAside())));
            Assert.Equal([MediaAssetState.Active, MediaAssetState.Upgraded], (await _lab.AssetsAsync()).Select(asset => asset.State).Order());
            await _lab.AssertCatalogueAgreesWithLibraryAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_one_path_the_file_is_described_by_the_landing_it_came_from(bool isFirstHeardOfLast)
    {
        await LandAsync(_film, [_film], $"first/{NewRelease}.mkv", height: 720);
        await LandAsync(_film, [_film], $"second/{NewRelease}.mkv", height: 1080);

        await DeliverAsync(isFirstHeardOfLast);

        Assert.Equal(New, await _lab.PlayedForAsync(_film));
        Assert.Equal(1080, await HeightOfAsync(_lab.Managed.PathOf(New)));
        var playing = Assert.Single(await _lab.AssetsAsync(), asset => asset.State == MediaAssetState.Active);
        Assert.Equal(1080, playing.CurrentVersion!.Streams.Single(stream => stream.Type == MediaStreamType.Video).Height);
        Assert.Equal(720, await HeightOfAsync(Assert.Single(_lab.SetAside())));
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    /// <summary>
    /// The first landing held two episodes and the second one of them: heard of in either order, the later one
    /// plays, and the file that alone has the other episode stays where it is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_only_the_first_landing_holds_is_counted_the_same_in_either_order(bool isFirstHeardOfLast)
    {
        var show = await _lab.AddShowAsync("Harbour Watch", 2014, "202");
        Guid[] episodes = [.. (await _lab.EpisodesAsync(show)).Select(episode => episode.Id)];
        await LandAsync(show, episodes, "Harbour.Watch.S01E01E02.720p.mkv", height: 720);
        await LandAsync(show, [episodes[0]], "Harbour.Watch.S01E01.1080p.mkv", height: 1080);

        await DeliverAsync(isFirstHeardOfLast);

        Assert.Equal(First, await _lab.PlayedForAsync(episodes[0]));
        Assert.Null(await _lab.PlayedForAsync(episodes[1]));
        Assert.True(File.Exists(_lab.Managed.PathOf(Both)));
        Assert.Empty(_lab.SetAside());
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
        await _lab.AssertNothingBrokeAsync(hasImported: true);
    }

    // -- helpers ----------------------------------------------------------------------------------

    /// <summary>Imports a finished download and tells nobody yet.</summary>
    private async Task LandAsync(Guid workId, IReadOnlyList<Guid> units, string name, int height)
    {
        var path = new MediaTree(_lab.PathOf("staging")).Video(name, height: height);
        await _lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new ProcessCompletedDownloadCommand(Uuid7.New(), Uuid7.New(), Uuid7.New(), workId, units[0], path, units),
            idempotencyKey: $"process-completed-download:{name}"));
        await _lab.WithAsync<CommandProcessor, int>(processor => processor.ProcessBatchAsync());
        _lab.Clock.Advance(TimeSpan.FromSeconds(3));
    }

    private async Task DeliverAsync(bool isFirstHeardOfLast)
    {
        if (isFirstHeardOfLast)
        {
            // What a delivery that failed looks like until its next try.
            await _lab.WithAsync<OperationsDbContext>(async database =>
            {
                var first = await database.Outbox
                    .Where(message => message.EventType == ImportEventNames.MediaAvailable && !message.Published)
                    .OrderBy(message => message.OccurredAt).FirstAsync();
                first.NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1);
                await database.SaveChangesAsync();
            });
            await _lab.SettleAsync();
            await _lab.WithAsync<OperationsDbContext>(database => database.Outbox
                .Where(message => !message.Published)
                .ExecuteUpdateAsync(set => set.SetProperty(message => message.NextAttemptAt, (DateTimeOffset?)null)));
        }

        await _lab.SettleAsync();
    }

    private static async Task<int> HeightOfAsync(string path)
    {
        var line = (await File.ReadAllLinesAsync(path))[0];
        return int.Parse(line[(line.IndexOf("height=", StringComparison.Ordinal) + "height=".Length)..], CultureInfo.InvariantCulture);
    }
}
