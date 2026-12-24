using System.Text;
using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Cinomni.Subtitles.Application;
using Cinomni.Subtitles.Contracts;
using Cinomni.Subtitles.Files;
using Cinomni.Subtitles.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Subtitles.Tests;

/// <summary>
/// A film somebody already had, in a folder Cinomni only reads: nothing is searched for it, nothing is
/// written beside it, and the subtitles it came with play.
/// </summary>
public sealed class AdoptedFileSubtitleTests : IAsyncLifetime
{
    private const string FilmPath = "/media/films/Metropolis (1927)/Metropolis (1927).mkv";
    private const string MovedPath = "/media/films/Classics/Metropolis.mkv";

    private readonly FakeSubtitleProvider _provider = new();
    private readonly FakeSubtitleFileStore _fileStore = new();
    private readonly AdoptedFolders _adopted = new();
    private ServiceProvider _host = null!;

    public async Task InitializeAsync() =>
        _host = await SubtitlesTestHost.CreateAsync(
            "cinomni_test_subtitles_adopted",
            _provider,
            _fileStore,
            configure: services =>
            {
                services.AddSingleton(new SubtitleSyncOptions());
                services.AddSingleton<ISpeechActivitySource>(new FakeSpeechActivitySource());
                services.AddSingleton<IAdoptedFiles>(_adopted);
                services.AddIntegrationEvent<MediaFileRelocated>(ImportEventNames.MediaFileRelocated);
            });

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Nothing_is_searched_for_or_written_beside_an_adopted_file()
    {
        // Act — the registration itself, somebody asking for it, and the pass over the whole library.
        var assetId = await AdoptAsync();
        await DrainAsync();
        await InScopeAsync<ISubtitleSearch>(search => search.SearchForAssetAsync(assetId));
        await InScopeAsync<SubtitleCatchUp>(catchUp => catchUp.EnqueueAsync());
        await DrainAsync();

        // Assert
        Assert.Empty(_provider.Searches);
        Assert.Empty(_provider.Downloads);
        Assert.Empty(_fileStore.Written);
        Assert.Empty(await ObtainedAsync(assetId));
    }

    [Fact]
    public async Task The_subtitles_it_came_with_are_recorded_where_they_are()
    {
        // Arrange
        var english = Place("Metropolis (1927).eng.srt");
        Place("Metropolis (1927).en.forced.srt");
        var unnamed = Place("Metropolis (1927).srt");
        Place("Metropolis (1927) Restored.es.srt");
        Place("Metropolis (1927).nfo");

        // Act — twice, as a redelivery would.
        var assetId = await AdoptAsync();
        await DrainAsync();
        await InScopeAsync<StoredSubtitles>(stored => stored.RecordAsync(assetId));
        await DrainAsync();

        // Assert
        var obtained = await ObtainedAsync(assetId);
        Assert.Equal(
            [("en", english), (StoredSidecar.Unknown, unnamed)],
            obtained.OrderBy(s => s.Language, StringComparer.Ordinal).Select(s => (s.Language, s.Path)));
        var version = Assert.Single((await LibraryAsync(assetId)).Versions);
        Assert.Equal(["en", "und"], version.Streams.Where(s => s.IsExternal).Select(s => s.Language).Order());
        Assert.Empty(_fileStore.Written);
        Assert.Empty(_provider.Searches);
    }

    [Fact]
    public async Task Synchronizing_one_of_them_is_refused_with_the_reason()
    {
        // Arrange
        Place("Metropolis (1927).en.srt");
        var assetId = await AdoptAsync();
        await DrainAsync();
        var subtitle = Assert.Single(await ObtainedAsync(assetId));

        // Act
        await using var scope = _host.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<SubtitleSyncCommands>().ResyncAsync(subtitle.Id);

        // Assert
        Assert.Equal("subtitles.adopted_file", result.Error.Code);
        Assert.Contains("only reads", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_is_written_beside_a_file_cinomni_imported_once_its_folder_is_adopted()
    {
        // Arrange — the library moved, and the folder it left behind was adopted with what was in it.
        _adopted.Folder = Path.GetDirectoryName(FilmPath)!;

        // Act
        await RegisterAsync(MediaFileOrigin.Imported);
        await DrainAsync();

        // Assert
        Assert.Empty(_provider.Searches);
        Assert.Empty(_fileStore.Written);
    }

    [Fact]
    public async Task A_subtitle_downloaded_before_its_folder_was_adopted_is_not_synchronized_there()
    {
        // Arrange
        var assetId = await RegisterAsync(MediaFileOrigin.Imported);
        await DrainAsync();
        var subtitle = Assert.Single(await ObtainedAsync(assetId));
        _adopted.Folder = Path.GetDirectoryName(FilmPath)!;

        // Act
        await using var scope = _host.CreateAsyncScope();
        var resync = await scope.ServiceProvider.GetRequiredService<SubtitleSyncCommands>().ResyncAsync(subtitle.Id);
        var pass = await scope.ServiceProvider.GetRequiredService<SubtitleSyncAnalyzer>().AnalyzeAsync(
            new SyncSubject(assetId, "en", Forced: false, SubtitleFormat.Srt, subtitle.Path));

        // Assert
        Assert.Equal("subtitles.adopted_file", resync.Error.Code);
        Assert.Equal(SubtitleSyncOutcome.Unsupported, pass.Verdict.Outcome);
        Assert.Contains("only reads", pass.Verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task They_follow_the_video_every_time_its_owner_moves_it()
    {
        // Arrange
        Place("Metropolis (1927).en.srt");
        var assetId = await AdoptAsync();
        await DrainAsync();

        // Act — there and back again: the second move must not read as a repetition of the first.
        await PublishAsync(new MediaFileRelocated(assetId, FilmPath, MovedPath, Revision: 2));
        await DrainAsync();
        var afterFirst = Assert.Single(await ObtainedAsync(assetId)).Path;
        await PublishAsync(new MediaFileRelocated(assetId, MovedPath, FilmPath, Revision: 3));
        await DrainAsync();

        // Assert
        Assert.Equal("/media/films/Classics/Metropolis.en.srt", afterFirst);
        Assert.Equal("/media/films/Metropolis (1927)/Metropolis (1927).en.srt", Assert.Single(await ObtainedAsync(assetId)).Path);
    }

    [Theory]
    [InlineData("Film.srt", "und", false, false, SubtitleFormat.Srt)]
    [InlineData("Film.en.srt", "en", false, false, SubtitleFormat.Srt)]
    [InlineData("Film.spa.forced.srt", "es", true, false, SubtitleFormat.Srt)]
    [InlineData("Film.pt-BR.sdh.ass", "pt", false, true, SubtitleFormat.Ass)]
    [InlineData("Film.en.hi.vtt", "en", false, true, SubtitleFormat.Vtt)]
    [InlineData("Film.hi.srt", "hi", false, false, SubtitleFormat.Srt)]
    public void A_stored_subtitle_says_in_its_name_what_it_is(
        string name, string language, bool forced, bool hearingImpaired, SubtitleFormat format)
    {
        var read = StoredSidecar.Read("/media/Film.mkv", $"/media/{name}");

        Assert.Equal(new StoredSidecar($"/media/{name}", language, forced, hearingImpaired, format), read);
    }

    [Theory]
    [InlineData("Film.jpg")]
    [InlineData("Film.idx")]
    [InlineData("Film.2.en.srt")]
    [InlineData("Film II.en.srt")]
    [InlineData("Film.en.fr.srt")]
    [InlineData("Other.en.srt")]
    public void A_file_that_is_not_this_videos_subtitle_is_left_alone(string name) =>
        Assert.Null(StoredSidecar.Read("/media/Film.mkv", $"/media/{name}"));

    // -- helpers ---------------------------------------------------------------------------------

    private string Place(string name)
    {
        var path = Path.Combine(Path.GetDirectoryName(FilmPath)!, name);
        _fileStore.Files[path] = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        return path;
    }

    private Task<Guid> AdoptAsync() => RegisterAsync(MediaFileOrigin.Adopted);

    private async Task<Guid> RegisterAsync(MediaFileOrigin origin)
    {
        var assetId = Uuid7.New();
        await using var scope = _host.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Metropolis", 1927, []);
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().AttachMediaFileAsync(new AttachMediaFileRequest(
            assetId,
            work.Value.Value,
            [work.Value.Value],
            FilmPath,
            2_000_000_000,
            [
                new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false),
                new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 6, null, null, null, null, true, false),
            ],
            Revision: 1,
            origin));
        return assetId;
    }

    private async Task InScopeAsync<TService>(Func<TService, Task> act)
        where TService : notnull
    {
        await using var scope = _host.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private Task PublishAsync(MediaFileRelocated moved) =>
        InScopeAsync<IServiceProvider>(services => services.GetRequiredService<IUnitOfWork>()
            .ExecuteAsync(token => services.GetRequiredService<IEventBus>().PublishAsync(moved, token)));

    private async Task<IReadOnlyList<SubtitleAssetSummary>> ObtainedAsync(Guid assetId)
    {
        await using var scope = _host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISubtitleQuery>().ListObtainedAsync(assetId);
    }

    private async Task<MediaAssetDetail> LibraryAsync(Guid assetId)
    {
        await using var scope = _host.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId));
        return Assert.IsType<MediaAssetDetail>(detail);
    }

    private async Task DrainAsync()
    {
        int handled;
        do
        {
            await using var scope = _host.CreateAsyncScope();
            handled = await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync()
                + await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync();
        }
        while (handled > 0);
    }

    /// <summary>The library folders, as Import knows them: one that a test adopts when it wants to.</summary>
    private sealed class AdoptedFolders : IAdoptedFiles
    {
        public string? Folder { get; set; }

        public Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Folder is not null && Path.GetDirectoryName(fullPath) == Folder);
    }
}
