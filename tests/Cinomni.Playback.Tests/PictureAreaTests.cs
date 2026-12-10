using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// A film that carries its black bars inside a 16:9 frame plays boxed in a window of any other shape.
/// Playback finds the picture inside the bars once per file, off the request path, and from then on
/// every ticket tells the player what to crop to. Against a real PostgreSQL, with a scripted detector in
/// place of FFmpeg.
/// </summary>
public sealed class PictureAreaTests : IAsyncLifetime
{
    private const int Width = 3840;
    private const int Height = 2160;
    private static readonly PixelRect Scope = new(0, 276, 3840, 1606);

    private readonly FakeMediaEncoder _encoder = new();
    private readonly ScriptedDetector _detector = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_picture", _encoder, services =>
            services.AddSingleton<IPictureAreaDetector>(_detector));

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_file_never_looked_at_plays_whole_and_is_asked_for_once()
    {
        var (assetId, _) = await RegisterAssetAsync();

        var first = await RequestAsync(assetId);
        var second = await RequestAsync(assetId);

        Assert.Null(first.Media!.PictureArea);
        Assert.Null(second.Media!.PictureArea);
        var rows = await RowsAsync();
        var row = Assert.Single(rows);
        Assert.Equal(PictureAreaOutcome.Pending, row.State);
    }

    [Fact]
    public async Task Once_its_bars_are_found_every_ticket_crops_to_the_picture()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await RequestAsync(assetId);
        _detector.Samples = [.. Enumerable.Repeat<PixelRect?>(Scope, PictureAreaRules.SampleCount)];

        Assert.True(await ProcessNextAsync());
        var ticket = await RequestAsync(assetId);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(versionId, row.VersionId);
        Assert.Equal(PictureAreaOutcome.Detected, row.State);
        Assert.Equal(new PictureAreaView(0, 0.1278, 1, 0.7435), ticket.Media!.PictureArea);
        // Sampled across the film, from the file Library holds.
        var call = Assert.Single(_detector.Calls);
        Assert.Equal(AssetPath, call.Path);
        Assert.Equal((Width, Height), (call.Width, call.Height));
        Assert.Equal(PictureAreaRules.SampleCount, call.Seconds.Count);
    }

    [Fact]
    public async Task A_file_just_imported_is_looked_at_before_anyone_plays_it()
    {
        var (assetId, versionId) = await RegisterAssetAsync();

        await DrainAsync();
        // A second request for the same file, however it arrives, changes nothing.
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICommandQueue>().EnqueueAsync(
                new Messaging.RequestPictureAreaCommand(assetId, versionId), idempotencyKey: $"test-again:{versionId}");
        }

        await DrainAsync();

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(versionId, row.VersionId);
        Assert.Equal(PictureAreaOutcome.Pending, row.State);
    }

    [Fact]
    public async Task The_library_imported_before_this_existed_is_asked_for_when_the_worker_starts()
    {
        // No import event will ever come for these files, and waiting for each one's first play would
        // show that play boxed.
        var (_, versionId) = await RegisterAssetAsync();

        Assert.Equal(1, await RequestMissingAsync());
        Assert.Equal(0, await RequestMissingAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(versionId, row.VersionId);
        Assert.Equal(PictureAreaOutcome.Pending, row.State);
    }

    [Fact]
    public async Task A_file_the_detector_keeps_failing_on_is_given_up_on_and_shown_whole()
    {
        var (assetId, _) = await RegisterAssetAsync();
        await RequestAsync(assetId);
        _detector.Failure = new InvalidOperationException("the decoder fell over");

        for (var pass = 0; pass <= PictureAreaProcessor.MaxAttempts; pass++)
        {
            Assert.True(await ProcessNextAsync());
        }

        var row = Assert.Single(await RowsAsync());
        Assert.Equal(PictureAreaOutcome.Undetermined, row.State);
        Assert.Equal("attempts-exhausted", row.Reason);
        Assert.Equal(PictureAreaProcessor.MaxAttempts, _detector.Calls.Count);
        Assert.False(await ProcessNextAsync());
        Assert.Null((await RequestAsync(assetId)).Media!.PictureArea);
    }

    [Fact]
    public async Task A_film_whose_picture_fills_the_frame_is_not_cropped()
    {
        var (assetId, _) = await RegisterAssetAsync();
        await RequestAsync(assetId);
        _detector.Samples = [.. Enumerable.Repeat<PixelRect?>(new PixelRect(0, 0, Width, Height), PictureAreaRules.SampleCount)];

        await ProcessNextAsync();

        Assert.Equal(PictureAreaOutcome.NoBars, Assert.Single(await RowsAsync()).State);
        Assert.Null((await RequestAsync(assetId)).Media!.PictureArea);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private const string AssetPath = "/data/library/Film.2016/Film.2016.mkv";

    private async Task<(Guid AssetId, Guid VersionId)> RegisterAssetAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Film", 2016, []);
        var assetId = Uuid7.New();
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId,
            WorkId: work.Value.Value,
            TargetIds: [Uuid7.New()],
            FullPath: AssetPath,
            Size: 6_000_000_000,
            Container: "matroska",
            Streams:
            [
                new MediaStreamInput(0, MediaStreamType.Video, "hevc", null, null, Width, Height, 10, null, true, false),
                new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 6, null, null, null, null, true, false),
            ],
            DurationSeconds: 6992));

        var asset = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId));
        return (assetId, asset!.Versions[0].Id.Value);
    }

    private async Task<PlaybackTicket> RequestAsync(Guid assetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().RequestPlaybackAsync(
            new Viewer(Uuid7.New(), IsAdministrator: false),
            assetId,
            new ClientCapability(["matroska"], ["hevc"], ["aac"], MaxHeight: null));
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        return result.Value;
    }

    private async Task<bool> ProcessNextAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PictureAreaProcessor>().ProcessNextAsync();
    }

    private async Task<int> RequestMissingAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PictureAreaProcessor>().RequestMissingAsync();
    }

    private async Task<List<PictureArea>> RowsAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().PictureAreas.AsNoTracking().ToListAsync();
    }

    private async Task DrainAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
        while (await relay.ProcessBatchAsync() > 0)
        {
        }

        var commands = scope.ServiceProvider.GetRequiredService<CommandProcessor>();
        while (await commands.ProcessBatchAsync() > 0)
        {
        }
    }

    private sealed class ScriptedDetector : IPictureAreaDetector
    {
        public List<(string Path, int Width, int Height, IReadOnlyList<double> Seconds)> Calls { get; } = [];

        public IReadOnlyList<PixelRect?> Samples { get; set; } = [];

        public Exception? Failure { get; set; }

        public bool IsAvailable => true;

        public Task<IReadOnlyList<PixelRect?>> SampleAsync(
            string path, int frameWidth, int frameHeight, IReadOnlyList<double> seconds, CancellationToken cancellationToken = default)
        {
            Calls.Add((path, frameWidth, frameHeight, seconds));
            return Failure is not null ? Task.FromException<IReadOnlyList<PixelRect?>>(Failure) : Task.FromResult(Samples);
        }
    }
}
