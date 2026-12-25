using System.Collections.Concurrent;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// The slots of players that are gone, and of those that only look it. A client that dies says nothing, so all the
/// server has is silence, and how much of it means death depends on what the player last said of itself: a page on
/// the screen reports every ten seconds, one in the background once a minute, a suspended one not at all. Every
/// minute here is the test's own clock.
/// </summary>
public sealed class AbandonedStreamTests : IAsyncLifetime, IDisposable
{
    private const int NodeLimit = 3;
    private const int AccountLimit = 2;

    /// <summary>The runtime of every film here, in ticks: the positions of the tests are written on its scale.</summary>
    private const long RuntimeTicks = 1000;

    /// <summary>What a player on the screen does, playing or paused.</summary>
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(10);

    /// <summary>What is left of it in a background tab the browser has slowed down.</summary>
    private static readonly TimeSpan BackgroundHeartbeat = TimeSpan.FromMinutes(1);

    private static readonly ClientCapability NeedsConversion = new(["matroska"], ["vp9"], ["aac"], MaxHeight: null);

    private static readonly ClientCapability PlaysTheFile = new(["matroska"], ["h264"], ["aac"], MaxHeight: null);

    private readonly FakeMediaEncoder _encoder = new() { WritesOutput = true };
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private readonly PlaybackOptions _options = new()
    {
        MaxConcurrentTranscodes = NodeLimit,
        MaxTranscodesPerAccount = AccountLimit,
        TranscodeRoot = Path.Combine(Path.GetTempPath(), "cinomni-abandoned-streams", Guid.NewGuid().ToString("N")),
    };

    private readonly ConcurrentQueue<Guid> _completions = [];
    private readonly Dictionary<PlaybackSessionId, Guid> _owners = [];
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_options.TranscodeRoot);
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_abandoned", _encoder, services =>
        {
            services.AddSingleton(_options);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(_completions);
            services.AddScoped<IEventHandler<PlaybackCompleted>, CompletionCounter>();
        });
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    public void Dispose()
    {
        if (Directory.Exists(_options.TranscodeRoot))
        {
            Directory.Delete(_options.TranscodeRoot, recursive: true);
        }
    }

    // -- a player that died ----------------------------------------------------------------------

    [Fact]
    public async Task An_account_at_its_limit_gets_the_slot_of_its_own_player_that_died()
    {
        var member = Guid.NewGuid();
        var dead = await PlayAsync(member);
        var alive = await PlayAsync(member);
        await ReportAsync(member, dead, position: 100);
        await PassAsync(TimeSpan.FromSeconds(70), Heartbeat, () => ReportAsync(member, alive, position: 200));

        var next = await RequestAsync(member);

        Assert.True(next.IsSuccess, next.IsFailure ? next.Error.Message : null);
        await AssertReclaimedAsync(dead, PlaybackEndReason.Idle);
        await AssertPlayingAsync(alive);
        Assert.Equal(100, (await ProgressAsync(member, dead))?.PositionTicks); // the place it had reached is kept
        Assert.Equal(AccountLimit, Transcodes.Count);
    }

    [Fact]
    public async Task A_full_server_takes_back_the_slot_of_a_dead_player_whoever_it_was()
    {
        var dead = await PlayAsync(Guid.NewGuid());
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var (firstAlive, secondAlive) = (await PlayAsync(first), await PlayAsync(second));
        await ReportAsync(OwnerOf(dead), dead, position: 100);
        await PassAsync(TimeSpan.FromSeconds(70), Heartbeat, async () =>
        {
            await ReportAsync(first, firstAlive, position: 100);
            await ReportAsync(second, secondAlive, position: 100, isPaused: true);
        });

        Assert.True((await RequestAsync(Guid.NewGuid())).IsSuccess);

        await AssertReclaimedAsync(dead, PlaybackEndReason.Idle);
        await AssertPlayingAsync(firstAlive);
        await AssertPlayingAsync(secondAlive);

        // The others are watching, so now the server really is full.
        var refused = await RequestAsync(Guid.NewGuid());
        Assert.Equal(PlaybackErrors.TranscodeLimit, refused.Error.Code);
        Assert.DoesNotContain("your account", refused.Error.Message, StringComparison.Ordinal);
    }

    /// <summary>The slot goes to one of them, and the other is refused: a stream is never ended twice.</summary>
    [Fact]
    public async Task Two_viewers_asking_at_once_for_the_slot_of_one_dead_player_do_not_both_get_it()
    {
        var dead = await PlayAsync(Guid.NewGuid());
        var alive = new[] { await PlayAsync(Guid.NewGuid()), await PlayAsync(Guid.NewGuid()) };
        await ReportAsync(OwnerOf(dead), dead, position: 100);
        await PassAsync(TimeSpan.FromSeconds(70), Heartbeat, async () =>
        {
            foreach (var stream in alive)
            {
                await ReportAsync(OwnerOf(stream), stream, position: 100);
            }
        });

        var (first, second) = (await RegisterAsync(), await RegisterAsync());
        var results = await Task.WhenAll(RequestAsync(Guid.NewGuid(), first), RequestAsync(Guid.NewGuid(), second));

        Assert.Single(results, result => result.IsSuccess);
        Assert.Equal(PlaybackErrors.TranscodeLimit, Assert.Single(results, result => result.IsFailure).Error.Code);
        Assert.Equal(NodeLimit, Transcodes.Count);
        await AssertReclaimedAsync(dead, PlaybackEndReason.Idle);
    }

    [Theory]
    [InlineData(false, 2)] // on the screen: twelve reports missed
    [InlineData(true, 5)]  // in the background a browser may have suspended it: the whole idle timeout
    [InlineData(null, 5)]  // a client that does not say gets the same
    public async Task With_nobody_waiting_a_silent_player_keeps_its_slot_longer(bool? isHidden, int minutes)
    {
        var viewer = Guid.NewGuid();
        var stream = await PlayAsync(viewer);
        await ReportAsync(viewer, stream, position: 100, isHidden: isHidden);

        _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(5));
        await SweepAsync();
        await AssertPlayingAsync(stream);

        _clock.Advance(TimeSpan.FromSeconds(10));
        await SweepAsync();
        await AssertReclaimedAsync(stream, PlaybackEndReason.Idle);
    }

    // -- players that are only quiet ---------------------------------------------------------------

    [Fact]
    public async Task A_film_paused_in_a_background_tab_keeps_its_slot_through_a_long_evening()
    {
        var viewer = Guid.NewGuid();
        var paused = await PlayAsync(viewer);
        ProcessOf(paused).Exit(0); // converted to the end long ago: what is held is the slot and the copy on disk
        await ReportAsync(viewer, paused, position: 100, isPaused: true, isHidden: true);
        await PlayAsync(Guid.NewGuid());
        await PlayAsync(Guid.NewGuid());

        await PassAsync(TimeSpan.FromHours(1), BackgroundHeartbeat, async () =>
        {
            await ReportAsync(viewer, paused, position: 100, isPaused: true, isHidden: true);
            await SweepAsync();
        });

        await AssertPlayingAsync(paused);
        Assert.Equal(PlaybackState.Paused, (await SessionAsync(paused)).State);
    }

    [Fact]
    public async Task A_page_the_browser_suspended_is_not_ended_for_somebody_elses_sake()
    {
        var suspended = await PlayAsync(Guid.NewGuid());
        await ReportAsync(OwnerOf(suspended), suspended, position: 100, isPaused: true, isHidden: true);
        var silent = await PlayAsync(Guid.NewGuid()); // a client that never said where it is
        var alive = await PlayAsync(Guid.NewGuid());
        await PassAsync(TimeSpan.FromMinutes(3), Heartbeat, () => ReportAsync(OwnerOf(alive), alive, position: 100));

        Assert.Equal(PlaybackErrors.TranscodeLimit, (await RequestAsync(Guid.NewGuid())).Error.Code);

        await AssertPlayingAsync(suspended);
        await AssertPlayingAsync(silent);
        await AssertPlayingAsync(alive);
    }

    /// <summary>
    /// The report a page sends as it is hidden overtakes the one it had just sent on the screen, and then it is
    /// suspended: the one that arrives last must not make it look like a player that died.
    /// </summary>
    [Fact]
    public async Task A_late_report_does_not_put_a_hidden_page_back_on_the_screen()
    {
        var viewer = Guid.NewGuid();
        var suspended = await PlayAsync(viewer);
        await ReportAsync(viewer, suspended, position: 110, isHidden: true, sequence: 2);
        await ReportAsync(viewer, suspended, position: 100, isHidden: false, sequence: 1);

        _clock.Advance(TimeSpan.FromMinutes(4));
        await SweepAsync();

        await AssertPlayingAsync(suspended);
    }

    [Fact]
    public async Task A_short_network_cut_costs_a_player_nothing_even_on_a_full_server()
    {
        var viewer = Guid.NewGuid();
        var stream = await PlayAsync(viewer);
        await PlayAsync(Guid.NewGuid());
        await PlayAsync(Guid.NewGuid());
        await ReportAsync(viewer, stream, position: 100);
        _clock.Advance(TimeSpan.FromSeconds(50));

        Assert.True((await RequestAsync(Guid.NewGuid())).IsFailure);

        Assert.True(await ReportAsync(viewer, stream, position: 150));
        await AssertPlayingAsync(stream);
    }

    [Fact]
    public async Task Asking_for_segments_keeps_a_player_alive_when_its_reports_do_not_arrive()
    {
        var viewer = Guid.NewGuid();
        var stream = await PlayAsync(viewer);
        ProcessOf(stream).Exit(0);
        await ReportAsync(viewer, stream, position: 100);

        await PassAsync(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(50), async () =>
        {
            await using var scope = _provider.CreateAsyncScope();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<PlaybackStreamer>()
                .ResolveHlsFileAsync(Watcher(viewer), stream.SessionId, "seg_000.ts"));
            await SweepAsync();
        });

        await AssertPlayingAsync(stream);
    }

    // -- a player that comes back --------------------------------------------------------------------

    [Fact]
    public async Task A_player_that_comes_back_is_told_its_stream_is_over_and_its_position_still_counts()
    {
        var viewer = Guid.NewGuid();
        var asset = await RegisterAsync();
        var stream = (await RequestAsync(viewer, asset)).Value;
        Assert.True(await ReportAsync(viewer, stream, position: 100));
        _clock.Advance(TimeSpan.FromMinutes(3));
        await SweepAsync();

        Assert.False(await ReportAsync(viewer, stream, position: 140));

        Assert.Equal(140, (await ProgressAsync(viewer, stream))?.PositionTicks);
        Assert.Equal(0, Transcodes.Count); // being told is not getting the slot back

        // The player then opens it again by itself, where the viewer was.
        var again = await RequestAsync(viewer, asset, new PlaybackContinuation(stream.SessionId, IsAutomatic: true));
        Assert.True(again.IsSuccess);
        Assert.Equal(140, again.Value.ResumePositionTicks);
        Assert.True(await ReportAsync(viewer, again.Value, position: 150));
    }

    [Fact]
    public async Task A_player_that_comes_back_to_a_full_server_is_refused_like_anybody_else()
    {
        var late = Guid.NewGuid();
        var stream = await PlayAsync(late);
        await ReportAsync(late, stream, position: 100);
        var others = new[] { await PlayAsync(Guid.NewGuid()), await PlayAsync(Guid.NewGuid()) };
        await PassAsync(TimeSpan.FromSeconds(70), Heartbeat, async () =>
        {
            foreach (var other in others)
            {
                await ReportAsync(OwnerOf(other), other, position: 100);
            }
        });
        Assert.True((await RequestAsync(Guid.NewGuid())).IsSuccess); // takes the slot of the one that went quiet

        Assert.False(await ReportAsync(late, stream, position: 120));
        var again = await RequestAsync(late, continues: new PlaybackContinuation(stream.SessionId, IsAutomatic: true));

        Assert.Equal(PlaybackErrors.TranscodeLimit, again.Error.Code);
        Assert.Equal(NodeLimit, Transcodes.Count);
    }

    [Fact]
    public async Task Only_a_stream_that_is_over_is_said_to_be()
    {
        var viewer = Guid.NewGuid();
        var converted = await PlayAsync(viewer);
        var direct = (await RequestAsync(viewer, capability: PlaysTheFile)).Value;

        // Watched, with the credits still on their way.
        Assert.True(await ReportAsync(viewer, converted, position: 950));
        Assert.True(await ReportAsync(viewer, converted, position: 960));
        // A file played as it is has no stream to lose.
        Assert.True(await ReportAsync(viewer, direct, position: 950));
        Assert.True(await ReportAsync(viewer, direct, position: 960));
        // And nothing is said about a session that is not the caller's, or that never was.
        await StopAsync(viewer, converted);
        Assert.True(await ReportAsync(Guid.NewGuid(), converted, position: 1));
        Assert.True(await ReportAsync(viewer, converted with { SessionId = new PlaybackSessionId(Guid.NewGuid()) }, position: 1));
        Assert.False(await ReportAsync(viewer, converted, position: 970));
    }

    // -- one stream after another from the same player --------------------------------------------------

    [Fact]
    public async Task A_player_at_the_limit_can_change_its_own_stream()
    {
        var viewer = Guid.NewGuid();
        var other = await PlayAsync(viewer);
        var current = await PlayAsync(viewer);

        // A change of quality, say: the stop of the old stream is still on its way.
        var next = await RequestAsync(viewer, continues: new PlaybackContinuation(current.SessionId));

        Assert.True(next.IsSuccess, next.IsFailure ? next.Error.Message : null);
        await AssertReclaimedAsync(current, PlaybackEndReason.Stopped);
        await AssertPlayingAsync(other);
        await StopAsync(viewer, current); // and here it is
        await AssertPlayingAsync(next.Value);
    }

    // -- ending one's own stream from elsewhere ----------------------------------------------------------

    [Fact]
    public async Task A_viewer_sees_their_own_streams_and_nobody_elses()
    {
        var member = Guid.NewGuid();
        var first = await PlayAsync(member);
        await ReportAsync(member, first, position: 100, isPaused: true);
        _clock.Advance(TimeSpan.FromSeconds(40));
        var second = await PlayAsync(member);
        await RequestAsync(member, capability: PlaysTheFile); // takes no slot
        await PlayAsync(Guid.NewGuid());

        var held = await HeldAsync(member);

        Assert.Equal([second.SessionId, first.SessionId], held.Select(stream => stream.SessionId));
        Assert.Equal([false, true], held.Select(stream => stream.IsPaused));
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(40)], held.Select(stream => stream.Silent));
        Assert.Equal((await SessionAsync(first)).AssetId, held[1].AssetId);
        Assert.Empty(await HeldAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Ending_one_frees_its_slot_at_once_and_however_often_it_is_asked_it_ends_once()
    {
        var member = Guid.NewGuid();
        var living = await PlayAsync(member);
        await PlayAsync(member);
        await ReportAsync(member, living, position: 300);
        Assert.Equal(PlaybackErrors.TranscodeLimit, (await RequestAsync(member)).Error.Code);

        await EndAsync(member, living);
        await EndAsync(member, living);
        await StopAsync(member, living);
        await SweepAsync();

        await AssertReclaimedAsync(living, PlaybackEndReason.EndedElsewhere);
        Assert.Equal(1, await CompletionsAsync(living));
        Assert.True((await RequestAsync(member)).IsSuccess);
        Assert.Equal(300, (await ProgressAsync(member, living))?.PositionTicks);
    }

    /// <summary>At 950 of 1,000 the film counts as watched and its session is over, while the credits still hold the slot.</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(950)]
    public async Task The_player_it_was_taken_from_does_not_take_it_back_by_itself_but_its_viewer_can(long position)
    {
        var member = Guid.NewGuid();
        var asset = await RegisterAsync();
        var ended = (await RequestAsync(member, asset)).Value;
        await ReportAsync(member, ended, position);
        await EndAsync(member, ended);

        Assert.False(await ReportAsync(member, ended, position + 10));
        var automatic = await RequestAsync(member, asset, new PlaybackContinuation(ended.SessionId, IsAutomatic: true));

        Assert.Equal(PlaybackErrors.StreamEnded, automatic.Error.Code);
        Assert.Equal(0, Transcodes.Count);
        var chosen = await RequestAsync(member, asset, new PlaybackContinuation(ended.SessionId));
        Assert.True(chosen.IsSuccess);
        Assert.Equal(position < 900 ? position + 10 : 0, chosen.Value.ResumePositionTicks);
    }

    [Fact]
    public async Task A_film_that_was_watched_and_is_over_keeps_that_as_its_ending()
    {
        var member = Guid.NewGuid();
        var watched = (await RequestAsync(member, await RegisterAsync())).Value;
        await ReportAsync(member, watched, position: 950);
        await StopAsync(member, watched);

        await EndAsync(member, watched);

        Assert.Equal(PlaybackEndReason.Watched, (await SessionAsync(watched)).EndReason);
    }

    [Fact]
    public async Task No_account_can_end_the_stream_of_another()
    {
        var owner = Guid.NewGuid();
        var stream = await PlayAsync(owner);
        await ReportAsync(owner, stream, position: 100);
        var stranger = Guid.NewGuid();

        await EndAsync(stranger, stream);
        await StopAsync(stranger, stream);
        Assert.True((await RequestAsync(stranger, continues: new PlaybackContinuation(stream.SessionId))).IsSuccess);
        Assert.True((await RequestAsync(stranger, continues: new PlaybackContinuation(stream.SessionId, IsAutomatic: true))).IsSuccess);

        await AssertPlayingAsync(stream);
        Assert.Null((await SessionAsync(stream)).EndReason);
    }

    // -- helpers -------------------------------------------------------------------------------------------

    private ActiveTranscodes Transcodes => _provider.GetRequiredService<ActiveTranscodes>();

    private Guid OwnerOf(PlaybackTicket stream) => _owners[stream.SessionId];

    private static Viewer Watcher(Guid userId) => new(userId, IsAdministrator: false);

    /// <summary>Lets the clock run, doing something at every step.</summary>
    private async Task PassAsync(TimeSpan time, TimeSpan step, Func<Task> each)
    {
        for (var passed = TimeSpan.Zero; passed < time; passed += step)
        {
            _clock.Advance(step);
            await each();
        }
    }

    private async Task<PlaybackTicket> PlayAsync(Guid userId)
    {
        var result = await RequestAsync(userId);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        Assert.Equal(PlaybackMethod.Transcode, result.Value.Method);
        _owners[result.Value.SessionId] = userId;
        return result.Value;
    }

    private async Task<Result<PlaybackTicket>> RequestAsync(
        Guid userId, Guid? asset = null, PlaybackContinuation? continues = null, ClientCapability? capability = null)
    {
        var assetId = asset ?? await RegisterAsync();
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>()
            .RequestPlaybackAsync(Watcher(userId), assetId, capability ?? NeedsConversion, continues: continues);
    }

    private async Task<bool> ReportAsync(
        Guid userId, PlaybackTicket stream, long position, bool isPaused = false, bool? isHidden = false, long? sequence = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>()
            .ReportProgressAsync(Watcher(userId), stream.SessionId, position, RuntimeTicks, isPaused, sequence: sequence, isHidden: isHidden);
    }

    private async Task StopAsync(Guid userId, PlaybackTicket stream)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().StopPlaybackAsync(userId, stream.SessionId);
    }

    private async Task EndAsync(Guid userId, PlaybackTicket stream)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().EndStreamAsync(userId, stream.SessionId);
    }

    private async Task<IReadOnlyList<HeldStreamView>> HeldAsync(Guid userId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackQuery>().GetHeldStreamsAsync(userId);
    }

    private async Task SweepAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TranscodeSweep>().RunAsync();
    }

    /// <summary>The slot, the FFmpeg process and what it wrote are gone, and the row says why.</summary>
    private async Task AssertReclaimedAsync(PlaybackTicket stream, PlaybackEndReason reason)
    {
        Assert.False(Transcodes.IsTracked(stream.SessionId.Value));
        Assert.True(ProcessOf(stream).Stopped);
        Assert.False(Directory.Exists(OutputOf(stream)));
        var session = await SessionAsync(stream);
        Assert.Equal(PlaybackState.Completed, session.State);
        Assert.Equal(reason, session.EndReason);
        Assert.Equal(TranscodeState.Cleaned, Assert.Single(session.TranscodeJobs).State);
    }

    private async Task AssertPlayingAsync(PlaybackTicket stream)
    {
        Assert.True(Transcodes.IsTracked(stream.SessionId.Value));
        Assert.False(ProcessOf(stream).Stopped);
        Assert.True(Directory.Exists(OutputOf(stream)));
        Assert.Null((await SessionAsync(stream)).EndReason);
    }

    private string OutputOf(PlaybackTicket stream) => Path.Combine(_options.TranscodeRoot, stream.SessionId.Value.ToString("D"));

    private FakeRunningTranscode ProcessOf(PlaybackTicket stream) =>
        _encoder.Processes[_encoder.Requests.FindIndex(request => request.OutputDirectory == OutputOf(stream))];

    private async Task<PlaybackSession> SessionAsync(PlaybackTicket stream)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().Sessions
            .AsNoTracking()
            .Include(s => s.TranscodeJobs)
            .SingleAsync(s => s.Id == stream.SessionId.Value);
    }

    private async Task<PlaybackProgressView?> ProgressAsync(Guid userId, PlaybackTicket stream)
    {
        var asset = (await SessionAsync(stream)).AssetId;
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackQuery>().GetProgressAsync(Watcher(userId), asset);
    }

    /// <summary>How many times the rest of the application was told that this stream had ended.</summary>
    private async Task<int> CompletionsAsync(PlaybackTicket stream)
    {
        await using var scope = _provider.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
        while (await relay.ProcessBatchAsync() > 0)
        {
        }

        return _completions.Count(id => id == stream.SessionId.Value);
    }

    private async Task<Guid> RegisterAsync()
    {
        var assetId = Uuid7.New();
        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>()
            .AddMovieAsync($"Abandoned {assetId:N}", 2024, []);
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId,
            WorkId: work.Value.Value,
            TargetIds: [Uuid7.New()],
            FullPath: $"/data/library/Abandoned/{assetId:N}.mkv",
            Size: 2_000_000_000,
            Container: "matroska",
            Streams:
            [
                new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false),
                new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 6, null, null, null, null, true, false),
            ],
            DurationSeconds: TimeSpan.FromTicks(RuntimeTicks).TotalSeconds));
        return assetId;
    }

    private sealed class CompletionCounter(ConcurrentQueue<Guid> completions) : IEventHandler<PlaybackCompleted>
    {
        public Task HandleAsync(PlaybackCompleted domainEvent, CancellationToken cancellationToken = default)
        {
            completions.Enqueue(domainEvent.SessionId);
            return Task.CompletedTask;
        }
    }
}
