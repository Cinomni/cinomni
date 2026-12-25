using System.Globalization;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// A file this server cannot convert as fast as it plays — 4K HDR on the CPU — gets a copy made ahead of
/// time, in the background, that every browser plays as it is. The stream that fell behind asks for it,
/// a viewer is told when it will be ready, and from then on it plays at once. Against a real PostgreSQL,
/// with scripted stand-ins for FFmpeg that write what FFmpeg would.
/// </summary>
public sealed class PreparedCopyTests : IAsyncLifetime, IDisposable
{
    /// <summary>A short film: five six-second pieces.</summary>
    private const double Runtime = 30;
    private const long SourceSize = 6_000_000_000;

    private static readonly ClientCapability Browser = new(["mp4", "webm"], ["h264"], ["aac"], MaxHeight: null);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-prepared-copies", Guid.NewGuid().ToString("N"));
    private readonly ScriptedEncoder _encoder = new();
    private readonly ScriptedAssembler _assembler = new();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private readonly Settings _settings = new();
    private ServiceProvider _provider = null!;

    private string Transcodes => Path.Combine(_root, "transcodes");

    private string Prepared => Path.Combine(_root, "prepared");

    private string SourcePath => Path.Combine(_root, "library", "Film.2160p.mkv");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Transcodes);
        Directory.CreateDirectory(Path.GetDirectoryName(SourcePath)!);
        File.WriteAllBytes(SourcePath, [0x1A, 0x45, 0xDF, 0xA3]);
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_prepared", new FakeMediaEncoder(), services =>
        {
            services.AddSingleton(new PlaybackOptions { TranscodeRoot = Transcodes, PreparedRoot = Prepared });
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IMediaEncoder>(_encoder);
            services.AddSingleton<IPreparedCopyAssembler>(_assembler);
            services.AddSingleton<ILiveOptions<PreparedCopyOptions>>(_settings);
        });

        // An FFmpeg build that tone-maps and draws picture subtitles, and no GPU: what the copy is for.
        _provider.GetRequiredService<HardwareCapabilitiesCache>().Publish(new HardwareCapabilities([])
        {
            ToneMapping = true,
            SubtitleOverlay = true,
        });
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_stream_that_cannot_keep_up_asks_for_a_copy_and_says_when_it_will_be_ready()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        var viewer = Guid.NewGuid();
        var ticket = Success(await RequestAsync(viewer, assetId));
        Assert.Equal(PlaybackMethod.Transcode, ticket.Method);

        // Half real time over a whole measured window: ended by the sweep, as any stream that falls behind.
        _clock.Advance(EncodeSpeed.WarmUp);
        WriteLivePlaylist(ticket, segments: 2);
        await SweepAsync();
        _clock.Advance(EncodeSpeed.Window);
        WriteLivePlaylist(ticket, segments: 7);
        await SweepAsync();

        var copy = Assert.Single(await CopiesAsync());
        Assert.Equal(versionId, copy.VersionId);
        Assert.Equal(1, copy.AudioStreamIndex);
        Assert.Equal(PreparedCopyState.Queued, copy.State);
        Assert.Equal(viewer, copy.RequestedBy);
        Assert.Equal(0.5, copy.Speed!.Value, precision: 3);
        Assert.Contains("0.50x real time", copy.Reason, StringComparison.Ordinal);

        await using var scope = _provider.CreateAsyncScope();
        var failure = (await scope.ServiceProvider.GetRequiredService<IPlaybackQuery>().GetSessionAsync(new Viewer(viewer, IsAdministrator: true), ticket.SessionId))!
            .Session.Failure!;
        Assert.Equal("playback.too_slow", failure.Code);
        Assert.Contains("preparing a copy that plays everywhere", failure.Message, StringComparison.Ordinal);
        Assert.Contains("should be ready in", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task While_its_copy_is_prepared_the_file_is_not_converted_again_and_the_viewer_is_told_when()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        Assert.True(await AskForCopyAsync(versionId, assetId));

        var refused = await RequestAsync(Guid.NewGuid(), assetId);

        Assert.True(refused.IsFailure);
        Assert.Equal(PlaybackErrors.Preparing, refused.Error.Code);
        Assert.Contains("4K HDR video", refused.Error.Message, StringComparison.Ordinal);
        Assert.Contains("It is next in line and should be ready in", refused.Error.Message, StringComparison.Ordinal);
        Assert.Empty(_encoder.Requests);
    }

    [Fact]
    public async Task With_copies_turned_off_nothing_is_asked_for_nothing_is_made_and_the_file_converts_live()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        Assert.True(await AskForCopyAsync(versionId, assetId));
        _settings.Value = new PreparedCopyOptions { Enabled = false };

        Assert.False(await AskForCopyAsync(versionId, assetId, audio: null));
        Assert.False(await RunNextAsync());
        var ticket = Success(await RequestAsync(Guid.NewGuid(), assetId));

        // A queued copy nothing will make must not stand in the way of playing the file.
        Assert.Equal(PlaybackMethod.Transcode, ticket.Method);
    }

    [Fact]
    public async Task The_worker_makes_the_copy_and_the_next_play_is_direct_play_of_it()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);

        Assert.True(await RunNextAsync());

        var copy = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Ready, copy.State);
        Assert.Equal(ScriptedAssembler.Bytes, copy.SizeBytes);
        Assert.Equal(SourceSize, copy.SourceSize);
        Assert.Equal(Runtime, copy.PreparedSeconds);
        Assert.Equal([PreparedCopyStore.FileName], Directory.EnumerateFileSystemEntries(CopyDirectory(copy.Id)).Select(Path.GetFileName));

        // One pass from the start: picture only, at the lowest priority, numbered and timed from zero.
        var pass = Assert.Single(_encoder.Requests);
        Assert.True(pass is { VideoOnly: true, Background: true, StartSeconds: 0, SegmentStartNumber: 0, ToneMap: true });
        Assert.Equal(PreparedCopyProcessor.TimestampBase, pass.TimestampOffsetSeconds);
        Assert.Equal(SourcePath, pass.InputPath);
        Assert.Equal(1080, pass.MaxHeight);
        // Then the join: the sound from the source, the picture put back where it starts.
        var join = Assert.Single(_assembler.Assemblies);
        Assert.Equal((SourcePath, 1, 0.04), (join.SourcePath, join.AudioStreamIndex, join.VideoStartSeconds));
        Assert.Equal("ffconcat version 1.0\nfile seg_000.ts\nfile seg_001.ts\nfile seg_002.ts\nfile seg_003.ts\nfile seg_004.ts\n", _assembler.Lists[0]);

        var viewer = Guid.NewGuid();
        var ticket = Success(await RequestAsync(viewer, assetId));
        Assert.Equal(PlaybackMethod.DirectPlay, ticket.Method);
        Assert.True(ticket.Plan.PreparedCopy);
        Assert.Contains(ticket.Plan.Decisions, d => d is { Property: "preparedCopy", Verdict: "ok" });
        Assert.Contains(ticket.Plan.TranscodeReasons, r => r.Contains("0.65x real time", StringComparison.Ordinal));
        Assert.Single(_encoder.Requests); // nothing converted for this viewer

        await using var scope = _provider.CreateAsyncScope();
        var session = await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().Sessions.AsNoTracking()
            .SingleAsync(s => s.Id == ticket.SessionId.Value);
        Assert.Equal(copy.Id, session.PreparedCopyId);
        Assert.Equal(SourcePath, session.FullPath); // subtitles are still read from the library file
        var served = await scope.ServiceProvider.GetRequiredService<PlaybackStreamer>()
            .ResolveDirectFileAsync(new Viewer(viewer, IsAdministrator: false), ticket.SessionId);
        Assert.Equal(Path.Combine(CopyDirectory(copy.Id), PreparedCopyStore.FileName), served!.Path);
        Assert.Equal("video/mp4", served.ContentType);
        Assert.NotNull(Assert.Single(await CopiesAsync()).LastPlayedAt);
    }

    [Fact]
    public async Task A_pass_cut_short_carries_on_from_its_last_finished_piece()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        // The system stops FFmpeg for memory after two pieces, part way into the third.
        _encoder.Passes.Enqueue(new Pass(Pieces: 2, ExitCode: 137, Partial: true));

        Assert.True(await RunNextAsync());
        var interrupted = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Queued, interrupted.State);
        Assert.Equal(12, interrupted.PreparedSeconds);
        Assert.Equal(0, interrupted.Attempts); // it moved forward: not held against it

        Assert.True(await RunNextAsync());

        Assert.Equal(PreparedCopyState.Ready, Assert.Single(await CopiesAsync()).State);
        // The pieces are timed from the first picture, which starts 0.04 s into this file: the seek counts
        // from the file's start, so it goes that much further, and the timestamps follow it.
        var resumed = _encoder.Requests[1];
        Assert.Equal(12.04, resumed.StartSeconds);
        Assert.Equal(2, resumed.SegmentStartNumber);
        Assert.Equal(PreparedCopyProcessor.TimestampBase + 12.04, resumed.TimestampOffsetSeconds);
        Assert.Contains("file seg_002.ts\n", _assembler.Lists[0], StringComparison.Ordinal);
        Assert.Equal(5, _assembler.Lists[0].Split('\n').Count(line => line.StartsWith("file ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_copy_that_keeps_failing_without_progress_is_given_up_on_and_can_be_asked_for_again()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        for (var pass = 0; pass < PreparedCopyProcessor.MaxAttempts; pass++)
        {
            _encoder.Passes.Enqueue(new Pass(Pieces: 0, ExitCode: 1, Diagnostics: "Invalid data found when processing input"));
        }

        for (var pass = 0; pass < PreparedCopyProcessor.MaxAttempts; pass++)
        {
            Assert.True(await RunNextAsync());
        }

        var failed = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Failed, failed.State);
        Assert.Equal("It could not be made: FFmpeg exited with code 1.", failed.Failure);
        Assert.Contains("Invalid data", failed.Diagnostics, StringComparison.Ordinal);
        Assert.False(Directory.Exists(CopyDirectory(failed.Id)));
        Assert.False(await RunNextAsync());

        // A failed copy does not stop the file from converting live, and the next stream that falls behind asks again.
        Assert.Equal(PlaybackMethod.Transcode, Success(await RequestAsync(Guid.NewGuid(), assetId)).Method);
        Assert.True(await AskForCopyAsync(versionId, assetId));
        var again = Assert.Single(await CopiesAsync());
        Assert.Equal((PreparedCopyState.Queued, 0, null), (again.State, again.Attempts, again.Failure));
    }

    [Fact]
    public async Task A_join_that_fails_keeps_the_converted_picture_and_is_retried_without_converting_again()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        _assembler.FailNext = 1;

        Assert.True(await RunNextAsync());
        var waiting = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Queued, waiting.State);
        Assert.True(File.Exists(Path.Combine(CopyDirectory(waiting.Id), PreparedCopyStore.VideoDoneName)));

        Assert.True(await RunNextAsync());

        Assert.Equal(PreparedCopyState.Ready, Assert.Single(await CopiesAsync()).State);
        Assert.Single(_encoder.Requests);
        Assert.Equal(2, _assembler.Assemblies.Count);
    }

    [Fact]
    public async Task A_copy_asked_for_without_a_measured_speed_is_estimated_at_half_real_time()
    {
        var (assetId, versionId) = await RegisterAssetAsync();

        await using (var scope = _provider.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<PreparedCopies>().RequestAsync(
                versionId, assetId, 1, Guid.NewGuid(), "asked for", Runtime, measuredSpeed: null));
        }

        var copy = Assert.Single(await CopiesAsync());
        Assert.Null(copy.Speed);
        Assert.Equal(
            TimeSpan.FromSeconds(Runtime / PreparedCopyEstimate.AssumedSpeed) + TimeSpan.FromMinutes(2),
            PreparedCopyEstimate.Remaining(copy));
    }

    [Fact]
    public async Task A_pass_stopped_after_the_join_was_moved_into_place_finishes_without_converting_again()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        var copy = Assert.Single(await CopiesAsync());
        // What a host that died inside the last step leaves: the joined file in place, and some of what made it.
        var directory = CopyDirectory(copy.Id);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, PreparedCopyStore.FileName), new byte[777]);
        File.WriteAllBytes(Path.Combine(directory, "seg_003.ts"), [0x47]);
        File.WriteAllText(Path.Combine(directory, PreparedCopyStore.VideoDoneName), string.Empty);

        Assert.True(await RunNextAsync());

        var ready = Assert.Single(await CopiesAsync());
        Assert.Equal((PreparedCopyState.Ready, 777L), (ready.State, ready.SizeBytes));
        Assert.Empty(_encoder.Requests);
        Assert.Empty(_assembler.Assemblies);
        Assert.Equal([PreparedCopyStore.FileName], Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_claim_whose_release_could_not_be_saved_is_given_back_before_the_next_claim()
    {
        // A pass whose own release failed (the database went away) leaves the row Preparing. Nothing in this
        // process works on it any more, so the next pass gives it back instead of leaving the title refused.
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        await ExecuteAsync(db => db.PreparedCopies.ExecuteUpdateAsync(set => set
            .SetProperty(c => c.State, PreparedCopyState.Preparing)
            .SetProperty(c => c.Attempts, 1)
            .SetProperty(c => c.ClaimedAt, DateTimeOffset.UtcNow)));

        Assert.True(await RunNextAsync());

        Assert.Equal(PreparedCopyState.Ready, Assert.Single(await CopiesAsync()).State);
    }

    [Fact]
    public async Task A_claim_a_crash_left_behind_is_given_back_when_the_worker_starts()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        await ExecuteAsync(db => db.PreparedCopies.ExecuteUpdateAsync(set => set
            .SetProperty(c => c.State, PreparedCopyState.Preparing)
            .SetProperty(c => c.Attempts, 1)
            .SetProperty(c => c.ClaimedAt, DateTimeOffset.UtcNow)));

        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<PreparedCopyProcessor>().ReleaseClaimsAsync();
        }

        var copy = Assert.Single(await CopiesAsync());
        Assert.Equal((PreparedCopyState.Queued, 0, (DateTimeOffset?)null), (copy.State, copy.Attempts, copy.ClaimedAt));
    }

    [Fact]
    public async Task A_copy_whose_file_left_the_library_is_removed_and_a_directory_no_copy_names_goes()
    {
        await RegisterAssetAsync();
        Assert.True(await AskForCopyAsync(versionId: Guid.NewGuid(), assetId: Guid.NewGuid()));
        var stray = Path.Combine(Prepared, Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(stray);
        File.WriteAllBytes(Path.Combine(stray, "seg_000.ts"), [0x47]);

        int removed;
        await using (var scope = _provider.CreateAsyncScope())
        {
            removed = await scope.ServiceProvider.GetRequiredService<PreparedCopyProcessor>().ReconcileAsync();
        }

        Assert.Equal(1, removed);
        var copy = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Removed, copy.State);
        Assert.Equal("Its file left the library.", copy.Failure);
        Assert.False(Directory.Exists(stray));
    }

    [Fact]
    public async Task Room_is_made_from_the_copy_played_longest_ago_and_never_from_one_that_may_be_on_screen()
    {
        _settings.Value = new PreparedCopyOptions { SpaceGigabytes = 5 };
        var oldCopy = await SeedReadyCopyAsync(size: 3_000_000_000, playedAt: DateTimeOffset.UtcNow.AddDays(-3));
        var recentCopy = await SeedReadyCopyAsync(size: 3_000_000_000, playedAt: DateTimeOffset.UtcNow.AddHours(-1));
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);

        Assert.True(await RunNextAsync());

        var rows = (await CopiesAsync()).ToDictionary(c => c.Id);
        Assert.Equal(PreparedCopyState.Removed, rows[oldCopy].State);
        Assert.Equal("Its space was needed for a newer copy.", rows[oldCopy].Failure);
        Assert.Equal(PreparedCopyState.Ready, rows[recentCopy].State);
        Assert.Equal(PreparedCopyState.Ready, rows.Values.Single(c => c.VersionId == versionId).State);
    }

    [Fact]
    public async Task No_copy_is_removed_for_room_when_removing_them_all_would_not_be_enough()
    {
        // The budget is smaller than the new copy alone: throwing away the old one would only lose it.
        _settings.Value = new PreparedCopyOptions { SpaceGigabytes = 5 };
        var oldCopy = await SeedReadyCopyAsync(size: 1_000_000_000, playedAt: DateTimeOffset.UtcNow.AddDays(-3));
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId, duration: 4 * 3600);

        Assert.True(await RunNextAsync());

        var rows = (await CopiesAsync()).ToDictionary(c => c.Id);
        Assert.Equal(PreparedCopyState.Ready, rows[oldCopy].State);
        Assert.Equal(PreparedCopyState.Failed, rows.Values.Single(c => c.VersionId == versionId).State);
    }

    [Fact]
    public async Task A_viewer_who_chose_a_lower_quality_is_told_the_copy_plays_at_its_own_size()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        await RunNextAsync();

        await using var scope = _provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().RequestPlaybackAsync(
            new Viewer(Guid.NewGuid(), IsAdministrator: false), assetId, Browser, new PlaybackPreferences(Quality: "720p"));

        Assert.True(Success(result).Plan.PreparedCopy);
        Assert.Contains(result.Value.Plan.TranscodeReasons, r => r.EndsWith("the quality chosen does not apply to it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_copy_that_does_not_fit_fails_and_says_where_to_make_room()
    {
        _settings.Value = new PreparedCopyOptions { SpaceGigabytes = 5 };
        await SeedReadyCopyAsync(size: 5L * 1024 * 1024 * 1024, playedAt: DateTimeOffset.UtcNow.AddHours(-1));
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);

        Assert.True(await RunNextAsync());

        var failed = (await CopiesAsync()).Single(c => c.VersionId == versionId);
        Assert.Equal(PreparedCopyState.Failed, failed.State);
        Assert.Contains("Prepared copy space", failed.Failure, StringComparison.Ordinal);
        Assert.Empty(_encoder.Requests);
    }

    [Fact]
    public async Task A_ready_copy_of_a_file_that_changed_is_dropped_and_the_file_converts_live()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        await RunNextAsync();
        var copy = Assert.Single(await CopiesAsync());
        await ExecuteAsync(db => db.PreparedCopies.ExecuteUpdateAsync(set => set.SetProperty(c => c.SourceSize, 1L)));

        var ticket = Success(await RequestAsync(Guid.NewGuid(), assetId));

        Assert.Equal(PlaybackMethod.Transcode, ticket.Method);
        var removed = Assert.Single(await CopiesAsync());
        Assert.Equal(PreparedCopyState.Removed, removed.State);
        Assert.Equal("Its source file changed.", removed.Failure);
        Assert.False(Directory.Exists(CopyDirectory(copy.Id)));
    }

    [Fact]
    public async Task A_viewer_who_chose_a_picture_subtitle_is_not_given_the_copy_which_cannot_carry_it()
    {
        var (assetId, versionId) = await RegisterAssetAsync();
        await AskForCopyAsync(versionId, assetId);
        await RunNextAsync();

        await using var scope = _provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>().RequestPlaybackAsync(
            new Viewer(Guid.NewGuid(), IsAdministrator: false), assetId, Browser, new PlaybackPreferences(SubtitleStreamIndex: 2));

        Assert.Equal(PlaybackMethod.Transcode, Success(result).Method);
        Assert.False(result.Value.Plan.PreparedCopy);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private string CopyDirectory(Guid copyId) => Path.Combine(Prepared, copyId.ToString("D"));

    private async Task<(Guid AssetId, Guid VersionId)> RegisterAssetAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Film", 2016, []);
        var assetId = Uuid7.New();
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId,
            WorkId: work.Value.Value,
            TargetIds: [Uuid7.New()],
            FullPath: SourcePath,
            Size: SourceSize,
            Container: "matroska",
            Streams:
            [
                new MediaStreamInput(0, MediaStreamType.Video, "hevc", null, null, 3840, 2160, 10, VideoRangeType.Hdr10, true, false),
                new MediaStreamInput(1, MediaStreamType.Audio, "eac3", "eng", 6, null, null, null, null, true, false),
                new MediaStreamInput(2, MediaStreamType.Subtitle, "hdmv_pgs_subtitle", "eng", null, null, null, null, null, false, false),
            ],
            DurationSeconds: Runtime));

        var asset = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId));
        return (assetId, asset!.Versions[0].Id.Value);
    }

    private async Task<Result<PlaybackTicket>> RequestAsync(Guid viewer, Guid assetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackSessionCommands>()
            .RequestPlaybackAsync(new Viewer(viewer, IsAdministrator: false), assetId, Browser);
    }

    private static PlaybackTicket Success(Result<PlaybackTicket> result)
    {
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        return result.Value;
    }

    private async Task<bool> AskForCopyAsync(Guid versionId, Guid assetId, int? audio = 1, double duration = Runtime)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PreparedCopies>().RequestAsync(
            versionId, assetId, audio, Guid.NewGuid(), "converting it here ran at 0.65x real time", duration, 0.65);
    }

    private async Task<bool> RunNextAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PreparedCopyProcessor>().RunNextAsync();
    }

    private async Task SweepAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TranscodeSweep>().RunAsync();
    }

    private async Task<List<PreparedCopy>> CopiesAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().PreparedCopies.AsNoTracking().ToListAsync();
    }

    private async Task ExecuteAsync(Func<PlaybackDbContext, Task> change)
    {
        await using var scope = _provider.CreateAsyncScope();
        await change(scope.ServiceProvider.GetRequiredService<PlaybackDbContext>());
    }

    /// <summary>A ready copy of some other file, as a previous pass would have left it.</summary>
    private async Task<Guid> SeedReadyCopyAsync(long size, DateTimeOffset playedAt)
    {
        var id = Uuid7.New();
        await ExecuteAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO playback.prepared_copies
                (id, version_id, asset_id, audio_key, state, requested_by, reason, duration_seconds, prepared_seconds,
                 attempts, size_bytes, requested_at, completed_at, last_played_at, updated_at, version)
            VALUES ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, 1, {nameof(PreparedCopyState.Ready)}, {Guid.NewGuid()}, 'seeded',
                    7200, 7200, 1, {size}, {playedAt}, {playedAt}, {playedAt}, {playedAt}, 0)
            """));
        return id;
    }

    /// <summary>A live stream's playlist as FFmpeg writes it, listing this many six-second segments.</summary>
    private void WriteLivePlaylist(PlaybackTicket ticket, int segments)
    {
        var lines = new List<string> { "#EXTM3U", "#EXT-X-PLAYLIST-TYPE:EVENT", "#EXT-X-TARGETDURATION:6" };
        for (var i = 0; i < segments; i++)
        {
            lines.Add("#EXTINF:6.000000,");
            lines.Add($"seg_{i:000}.ts");
        }

        File.WriteAllLines(Path.Combine(Transcodes, ticket.SessionId.Value.ToString("D"), FfmpegCommand.ManifestName), lines);
    }

    private sealed record Pass(int? Pieces = null, int ExitCode = 0, bool Partial = false, string Diagnostics = "");

    /// <summary>
    /// Stands in for FFmpeg. A live stream gets a running process and a manifest, as before. A pass over a
    /// prepared copy writes the six-second pieces its script says — by default every one left — lists them
    /// in its playlist, and has already exited with the script's code.
    /// </summary>
    private sealed class ScriptedEncoder : IMediaEncoder
    {
        public List<TranscodeRequest> Requests { get; } = [];

        public Queue<Pass> Passes { get; } = new();

        public Task<TranscodeOutput> StartHlsAsync(TranscodeRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Directory.CreateDirectory(request.OutputDirectory);
            var manifest = Path.Combine(request.OutputDirectory, FfmpegCommand.ManifestName);
            var process = new FakeRunningTranscode();
            if (!request.VideoOnly)
            {
                File.WriteAllText(manifest, "#EXTM3U\n");
                return Task.FromResult(new TranscodeOutput(manifest, request.Backend, process));
            }

            var pass = Passes.TryDequeue(out var scripted) ? scripted : new Pass();
            var left = (int)Math.Ceiling((Runtime - request.StartSeconds) / 6);
            var count = Math.Min(pass.Pieces ?? left, left);
            var lines = new List<string> { "#EXTM3U", "#EXT-X-PLAYLIST-TYPE:EVENT", "#EXT-X-TARGETDURATION:6" };
            for (var i = 0; i < count; i++)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"seg_{request.SegmentStartNumber + i:000}.ts");
                File.WriteAllBytes(Path.Combine(request.OutputDirectory, name), [0x47]);
                lines.Add("#EXTINF:6.000000,");
                lines.Add(name);
            }

            if (pass.Partial)
            {
                File.WriteAllBytes(Path.Combine(request.OutputDirectory, $"seg_{request.SegmentStartNumber + count:000}.ts"), [0x47]);
            }

            File.WriteAllLines(manifest, lines);
            process.Exit(pass.ExitCode, pass.Diagnostics);
            return Task.FromResult(new TranscodeOutput(manifest, request.Backend, process));
        }
    }

    /// <summary>Stands in for the join: writes a file where it was told, or fails as many times as asked.</summary>
    private sealed class ScriptedAssembler : IPreparedCopyAssembler
    {
        public const long Bytes = 4096;

        public List<CopyAssembly> Assemblies { get; } = [];

        public List<string> Lists { get; } = [];

        public int FailNext { get; set; }

        public Task<double> VideoStartAsync(string sourcePath, CancellationToken cancellationToken = default) => Task.FromResult(0.04);

        public async Task<CopyAssemblyResult> AssembleAsync(
            CopyAssembly assembly,
            TimeSpan timeout,
            Func<int?, DateTimeOffset?, Task>? started = null,
            CancellationToken cancellationToken = default)
        {
            if (started is not null)
            {
                await started(null, null);
            }

            Assemblies.Add(assembly);
            Lists.Add(File.ReadAllText(assembly.SegmentListPath));
            if (FailNext > 0)
            {
                FailNext--;
                return new CopyAssemblyResult(false, 1, "Invalid data found");
            }

            File.WriteAllBytes(assembly.OutputPath, new byte[Bytes]);
            return new CopyAssemblyResult(true, 0, string.Empty);
        }
    }

    private sealed class Settings : ILiveOptions<PreparedCopyOptions>
    {
        public PreparedCopyOptions Value { get; set; } = PreparedCopyOptions.Default;

        public PreparedCopyOptions Current => Value;
    }
}
