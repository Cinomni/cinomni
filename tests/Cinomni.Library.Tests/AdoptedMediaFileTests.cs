using System.Collections.Concurrent;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Library.Tests;

/// <summary>
/// The file behind an asset, as scans report it: attached, changed, gone, back and forgotten, against a
/// real PostgreSQL. Whatever the order of the reports, the asset keeps its identity and Catalog's count
/// follows what can be played.
/// </summary>
public sealed class AdoptedMediaFileTests : IAsyncLifetime
{
    private const string FilmPath = "/media/films/Nosferatu (1922)/Nosferatu (1922).mkv";

    private readonly Sink _sink = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await LibraryTestHost.CreateAsync("cinomni_test_library_adopted", services =>
        {
            services.AddSingleton(_sink);
            services.AddScoped<IEventHandler<MediaAssetRegistered>, RegisteredSink>();
        });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task An_adopted_file_is_registered_as_somebody_elses()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();

        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await DrainAsync();

        var version = Assert.Single((await GetAsync(assetId)).Versions);
        Assert.Equal((MediaFileOrigin.Adopted, "Director's Cut"), (version.Origin, version.Edition));
        Assert.True(Assert.Single(_sink.Registered).Adopted);
    }

    [Fact]
    public async Task A_repeated_or_late_report_changes_nothing()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await CommandAsync(c => c.MarkFileMissingAsync(assetId, revision: 2));

        // The attach is delivered again after the file went missing.
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await DrainAsync();

        Assert.Equal(MediaAssetState.Missing, (await GetAsync(assetId)).Asset.State);
        Assert.Single(_sink.Registered);
    }

    [Fact]
    public async Task A_missing_file_that_returns_is_the_same_asset_and_the_same_version()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await DrainAsync();
        var before = Assert.Single((await GetAsync(assetId)).Versions).Id;

        await CommandAsync(c => c.MarkFileMissingAsync(assetId, revision: 2));
        await DrainAsync();
        var gone = await HasAssetAsync(workId);
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 3)));
        await DrainAsync();

        Assert.False(gone);
        Assert.True(await HasAssetAsync(workId));
        var detail = await GetAsync(assetId);
        Assert.Equal((MediaAssetState.Active, before), (detail.Asset.State, Assert.Single(detail.Versions).Id));
        Assert.Single(_sink.Registered);
    }

    [Fact]
    public async Task A_file_that_changed_where_it_is_keeps_the_asset_and_its_subtitles()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await CommandAsync(c => c.AddExternalSubtitleAsync(assetId, "es", forced: false));

        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 2) with { Size = 9_000 }));

        var detail = await GetAsync(assetId);
        var current = Assert.Single(detail.Versions, v => !v.Retired);
        Assert.Equal((9_000, detail.Asset.PrimaryVersionId), (current.Size, (MediaVersionId?)current.Id));
        Assert.Equal((2, "es"), Assert.Single(current.Streams, s => s.IsExternal) is var s ? (s.StreamIndex, s.Language!) : default);
    }

    [Fact]
    public async Task Two_copies_take_turns_and_only_one_plays()
    {
        var workId = await AddMovieAsync();
        var first = Uuid7.New();
        var second = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(first, workId, revision: 1)));

        await CommandAsync(c => c.AttachMediaFileAsync(
            Attach(second, workId, revision: 1) with { FullPath = "/media/more/Nosferatu.1922.mkv" }));
        await DrainAsync();

        Assert.Equal(MediaAssetState.Upgraded, (await GetAsync(first)).Asset.State);
        Assert.Equal(MediaAssetState.Active, (await GetAsync(second)).Asset.State);
        Assert.True(await HasAssetAsync(workId));
    }

    [Fact]
    public async Task Forgetting_a_file_takes_it_out_and_the_disk_index_still_knows_it()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));

        await CommandAsync(c => c.ForgetFileAsync(assetId, revision: 2));
        await DrainAsync();

        Assert.Equal(MediaAssetState.Removed, (await GetAsync(assetId)).Asset.State);
        Assert.False(await HasAssetAsync(workId));
        await using var scope = _provider.CreateAsyncScope();
        var tracked = Assert.Single(
            await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().FindFilesAsync([FilmPath, "/media/none.mkv"]));
        Assert.Equal(
            (assetId, MediaAssetState.Removed, MediaFileOrigin.Adopted, 2, true),
            (tracked.AssetId, tracked.State, tracked.Origin, tracked.FileRevision, tracked.IsCurrent));
    }

    [Fact]
    public async Task A_film_is_missing_its_file_until_the_file_is_back_or_the_library_stops_expecting_it()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await CommandAsync(c => c.MarkFileMissingAsync(assetId, revision: 2));
        await DrainAsync();
        Assert.Equal((false, 1), await MissingAsync(workId));
        Assert.Equal([workId], await UnitsMissingAFileAsync());

        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 3)));
        await DrainAsync();
        Assert.Equal((true, 0), await MissingAsync(workId));
        Assert.Empty(await UnitsMissingAFileAsync());

        await CommandAsync(c => c.MarkFileMissingAsync(assetId, revision: 4));
        await CommandAsync(c => c.ForgetFileAsync(assetId, revision: 5));
        await DrainAsync();
        Assert.Equal((false, 0), await MissingAsync(workId));
        Assert.Empty(await UnitsMissingAFileAsync());
    }

    [Fact]
    public async Task A_file_an_asset_played_before_is_not_its_current_one()
    {
        var workId = await AddMovieAsync();
        var assetId = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(assetId, workId, revision: 1)));
        await CommandAsync(c => c.AttachMediaFileAsync(
            Attach(assetId, workId, revision: 2) with { FullPath = "/media/more/Nosferatu.1922.mkv" }));

        await using var scope = _provider.CreateAsyncScope();
        var tracked = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>()
            .FindFilesAsync([FilmPath, "/media/more/Nosferatu.1922.mkv"]);

        Assert.Equal(
            [(FilmPath, false), ("/media/more/Nosferatu.1922.mkv", true)],
            tracked.Select(f => (f.FullPath, f.IsCurrent)).Order());
    }

    [Fact]
    public async Task Whoever_had_a_file_last_answers_for_it_however_old_its_asset_is()
    {
        var wrong = await AddMovieAsync();
        var right = Uuid7.New();
        var older = Uuid7.New();
        var newer = Uuid7.New();
        await CommandAsync(c => c.AttachMediaFileAsync(
            Attach(older, right, revision: 1) with { FullPath = "/media/more/Nosferatu.1922.mkv" }));
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(newer, wrong, revision: 1)));

        // The file is given to the title whose asset was there first, and that one goes too.
        await CommandAsync(c => c.ForgetFileAsync(newer, revision: 2));
        await CommandAsync(c => c.AttachMediaFileAsync(Attach(older, right, revision: 2)));
        await CommandAsync(c => c.ForgetFileAsync(older, revision: 3));

        await using var scope = _provider.CreateAsyncScope();
        var tracked = Assert.Single(await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().FindFilesAsync([FilmPath]));
        Assert.Equal((older, right), (tracked.AssetId, tracked.WorkId));
    }

    // -- helpers ---------------------------------------------------------------------------------

    private static AttachMediaFileRequest Attach(Guid assetId, Guid workId, int revision) => new(
        assetId,
        workId,
        [workId],
        FilmPath,
        4_000,
        [
            new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false),
            new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 2, null, null, null, null, true, false),
        ],
        revision,
        MediaFileOrigin.Adopted,
        Edition: "Director's Cut");

    /// <summary>A film that can be watched already, as Catalog marks it when it hears of the adoption itself.</summary>
    private async Task<Guid> AddMovieAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogCommands>();
        var added = await catalog.AddMovieAsync("Nosferatu", 1922, []);
        await catalog.MarkWorkAvailableAsync(added.Value.Value, Guid.Empty);
        return added.Value.Value;
    }

    private async Task CommandAsync(Func<ILibraryCommands, Task> act)
    {
        await using var scope = _provider.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<ILibraryCommands>());
    }

    private async Task<MediaAssetDetail> GetAsync(Guid assetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId));
        return Assert.IsType<MediaAssetDetail>(detail);
    }

    private async Task<bool> HasAssetAsync(Guid workId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogQuery>().GetByIdAsync(new WorkId(workId));
        return work!.HasAsset;
    }

    private async Task<(bool HasAsset, int MissingFiles)> MissingAsync(Guid workId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogQuery>().GetByIdAsync(new WorkId(workId));
        return (work!.HasAsset, work.MissingFileCount);
    }

    private async Task<IReadOnlyCollection<Guid>> UnitsMissingAFileAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var holdings = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().ListUnitHoldingsAsync();
        return [.. holdings.Where(holding => holding.IsExpected).Select(holding => holding.UnitId)];
    }

    private async Task DrainAsync()
    {
        int handled;
        do
        {
            await using var scope = _provider.CreateAsyncScope();
            handled = await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync()
                + await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync();
        }
        while (handled > 0);
    }

    private sealed class Sink
    {
        public ConcurrentQueue<MediaAssetRegistered> Registered { get; } = [];
    }

    private sealed class RegisteredSink(Sink sink) : IEventHandler<MediaAssetRegistered>
    {
        public Task HandleAsync(MediaAssetRegistered domainEvent, CancellationToken cancellationToken = default)
        {
            sink.Registered.Enqueue(domainEvent);
            return Task.CompletedTask;
        }
    }
}
