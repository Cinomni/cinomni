using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// The point of it all: a file that lies outside the library Cinomni manages is played from where it is,
/// and a person's place in it outlives whatever happens to the file.
/// </summary>
public sealed class PlaybackOfAdoptedFilesTests : IAsyncLifetime
{
    private const string Copper = "Copper Sky (2011)/Copper Sky (2011).mkv";
    private const string First = "Northern Line/Season 01/Northern Line S01E01.mkv";
    private const string Second = "Northern Line/Season 01/Northern Line S01E02.mkv";

    private static readonly Viewer Watcher = new(Uuid7.New(), IsAdministrator: false);

    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_playback");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [3]);
        _lab.Media.Video(Copper);
        _lab.Media.Video(First, seconds: 2700);
        _lab.Media.Video(Second, seconds: 2700);
        _folder = await _lab.AddFolderAsync();
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task An_adopted_film_plays_from_its_own_folder()
    {
        var film = await _lab.FileAsync(Copper);

        var ticket = await PlayAsync(film.AssetId);

        Assert.Equal(PlaybackMethod.DirectPlay, ticket.Method);
        var served = await _lab.WithAsync<PlaybackStreamer, ServableFile?>(streamer => streamer.ResolveDirectFileAsync(Watcher, ticket.SessionId));
        Assert.Equal(_lab.Media.PathOf(Copper), served!.Path);
        Assert.False(_lab.Media.Root.StartsWith(_lab.Managed.Root, StringComparison.Ordinal));
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task A_persons_place_in_a_film_survives_a_rename_an_absence_and_another_copy()
    {
        var film = await _lab.FileAsync(Copper);
        await WatchAsync(film.AssetId, minutes: 40);
        const string Renamed = "Copper Sky - the good one (2011).mkv";

        _lab.Media.Move(Copper, Renamed);
        await _lab.ScanAsync(_folder);
        await AssertPlaceAsync(Renamed);

        File.Move(_lab.Media.PathOf(Renamed), _lab.PathOf("elsewhere"));
        Assert.Equal("playback.file_missing", (await RequestAsync(film.AssetId)).Error.Code);
        await _lab.ScanAsync(_folder);
        Assert.Equal("playback.file_missing", (await RequestAsync(film.AssetId)).Error.Code);

        File.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf(Renamed));
        await _lab.ScanAsync(_folder);
        await AssertPlaceAsync(Renamed);

        _lab.Media.Video("Copper Sky (2011) 2160p.mkv", height: 2160);
        await _lab.ScanAsync(_folder);
        await _lab.ActAsync((actions, ids) => actions.UseCopyAsync(ids.Single()), "Copper Sky (2011) 2160p.mkv");
        await AssertPlaceAsync("Copper Sky (2011) 2160p.mkv");

        async Task AssertPlaceAsync(string path)
        {
            var file = await _lab.FileAsync(path);
            Assert.Equal((LibraryFileState.Registered, film.AssetId), (file.State, file.AssetId));
            var progress = await _lab.WithAsync<IPlaybackQuery, PlaybackProgressView?>(query => query.GetProgressAsync(Watcher.UserId, film.AssetId));
            Assert.Equal(TimeSpan.FromMinutes(40).Ticks, progress!.PositionTicks);
            Assert.True((await RequestAsync(film.AssetId)).IsSuccess);
        }
    }

    [Fact]
    public async Task After_an_episode_comes_the_next_one_that_is_there()
    {
        var first = await _lab.FileAsync(First);
        await WatchAsync(first.AssetId, minutes: 45);

        var next = await _lab.WithAsync<IPlaybackQuery, NextUpView?>(query => query.GetNextUpAsync(Watcher, first.WorkId!.Value));

        Assert.Equal((await _lab.FileAsync(Second)).AssetId, next!.AssetId);
    }

    private Task<Result<PlaybackTicket>> RequestAsync(Guid assetId) =>
        _lab.WithAsync<IPlaybackSessionCommands, Result<PlaybackTicket>>(playback => playback.RequestPlaybackAsync(
            Watcher, assetId, new ClientCapability(["matroska"], ["h264"], ["aac"], MaxHeight: null)));

    private async Task<PlaybackTicket> PlayAsync(Guid assetId)
    {
        var requested = await RequestAsync(assetId);
        Assert.True(requested.IsSuccess, requested.IsSuccess ? null : requested.Error.Message);
        return requested.Value;
    }

    private async Task WatchAsync(Guid assetId, int minutes)
    {
        var ticket = await PlayAsync(assetId);
        await _lab.WithAsync<IPlaybackSessionCommands>(playback => playback.ReportProgressAsync(
            Watcher, ticket.SessionId, TimeSpan.FromMinutes(minutes).Ticks, TimeSpan.FromMinutes(100).Ticks, isPaused: true));
        await _lab.WithAsync<IPlaybackSessionCommands>(playback => playback.StopPlaybackAsync(Watcher.UserId, ticket.SessionId));
        await _lab.SettleAsync();
    }
}
