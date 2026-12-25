using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Cinomni.Playback.Planning;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Playback.Tests;

/// <summary>
/// The pure parts of a prepared copy: its lifecycle, the arithmetic behind "ready in about…", the argv
/// that converts it in passes and joins it, and the plans it takes part in.
/// </summary>
public sealed class PreparedCopyUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    // -- lifecycle -----------------------------------------------------------------------------

    [Fact]
    public void A_copy_is_asked_for_queued_with_the_speed_that_fell_behind()
    {
        var copy = Request(speed: 0.65);

        Assert.Equal(PreparedCopyState.Queued, copy.State);
        Assert.Equal(0.65, copy.Speed);
        Assert.Equal(1, copy.AudioStreamIndex);
        Assert.True(copy.IsInProgress);
    }

    [Fact]
    public void A_file_with_no_audio_has_a_key_and_no_track()
    {
        var copy = PreparedCopy.Request(Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), "slow", 100, null, Now);

        Assert.Equal(PreparedCopy.NoAudio, copy.AudioKey);
        Assert.Null(copy.AudioStreamIndex);
        Assert.Null(copy.Speed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void A_copy_needs_a_runtime(double duration) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PreparedCopy.Request(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), "slow", duration, null, Now));

    [Fact]
    public void A_pass_that_was_cut_short_keeps_its_progress_and_goes_back_in_the_queue()
    {
        var copy = Claimed();
        copy.Start(6_000_000_000, "{}", Now);
        copy.RecordProgress(1200, 0.7, Now);

        copy.Release(refund: true, Now);

        Assert.Equal(PreparedCopyState.Queued, copy.State);
        Assert.Equal(1200, copy.PreparedSeconds);
        Assert.Equal(0, copy.Attempts);
        Assert.Null(copy.ProcessId);
    }

    [Fact]
    public void A_source_that_changed_size_drops_what_an_earlier_pass_converted()
    {
        var copy = Claimed();
        Assert.False(copy.Start(6_000_000_000, "{}", Now));
        copy.RecordProgress(600, 0.5, Now);
        copy.Release(refund: false, Now);
        ClaimAgain(copy);

        Assert.True(copy.Start(7_000_000_000, "{}", Now));

        Assert.Equal(0, copy.PreparedSeconds);
        Assert.Equal(7_000_000_000, copy.SourceSize);
    }

    [Fact]
    public void Progress_never_runs_past_the_runtime_and_an_unmeasured_speed_keeps_the_last()
    {
        var copy = Claimed();
        copy.Start(1, "{}", Now);

        copy.RecordProgress(99_999, null, Now);

        Assert.Equal(copy.DurationSeconds, copy.PreparedSeconds);
        Assert.Equal(0.65, copy.Speed);
    }

    [Fact]
    public void A_finished_copy_is_ready_and_a_failed_or_removed_one_can_be_asked_for_again()
    {
        var copy = Claimed();
        copy.Start(1, "{}", Now);
        copy.Complete(4_000_000_000, Now);
        Assert.Equal(PreparedCopyState.Ready, copy.State);
        Assert.False(copy.RequestAgain(Guid.NewGuid(), "again", 7000, 0.6, Now));

        Assert.True(copy.Remove("space", Now));
        Assert.False(copy.Remove("space", Now));
        Assert.True(copy.RequestAgain(Guid.NewGuid(), "again", 7000, 0.6, Now));

        Assert.Equal(PreparedCopyState.Queued, copy.State);
        Assert.Null(copy.SizeBytes);
        Assert.Null(copy.Failure);
        Assert.Equal(0, copy.Attempts);
    }

    [Fact]
    public void Only_a_ready_copy_is_marked_played_and_only_a_preparing_one_records_progress()
    {
        var copy = Request(speed: null);

        Assert.Throws<InvalidOperationException>(() => copy.MarkPlayed(Now));
        Assert.Throws<InvalidOperationException>(() => copy.RecordProgress(1, 1, Now));
        Assert.Throws<InvalidOperationException>(() => copy.Complete(1, Now));
    }

    [Fact]
    public void A_failure_keeps_only_the_end_of_what_ffmpeg_wrote()
    {
        var copy = Claimed();
        var diagnostics = new string('x', 2000) + "the end";

        copy.Fail("It could not be made.", diagnostics, Now);

        Assert.Equal(PreparedCopyState.Failed, copy.State);
        Assert.Equal(PreparedCopy.DiagnosticsMaxLength, copy.Diagnostics!.Length);
        Assert.EndsWith("the end", copy.Diagnostics, StringComparison.Ordinal);
    }

    // -- estimates -----------------------------------------------------------------------------

    [Fact]
    public void What_is_left_is_divided_by_the_speed_and_the_join_is_added()
    {
        var copy = Request(speed: 0.5, duration: 7200);

        // 7200 s of video at half speed, then a join of a hundredth of the runtime.
        Assert.Equal(TimeSpan.FromSeconds(14_400 + 120), PreparedCopyEstimate.Remaining(copy));
    }

    [Fact]
    public void Before_anything_was_measured_half_real_time_is_assumed()
    {
        var copy = Request(speed: null, duration: 600);

        Assert.Equal(TimeSpan.FromSeconds(1200) + TimeSpan.FromMinutes(2), PreparedCopyEstimate.Remaining(copy));
    }

    [Fact]
    public void A_copy_waits_for_the_one_being_made_and_the_older_requests()
    {
        var older = Request(speed: 1, duration: 600, requestedAt: Now.AddMinutes(-10));
        var mine = Request(speed: 1, duration: 600, requestedAt: Now);
        var newer = Request(speed: 1, duration: 600, requestedAt: Now.AddMinutes(10));

        var progress = PreparedCopyEstimate.Progress(mine, [newer, mine, older]);

        Assert.Equal(1, progress.Ahead);
        Assert.Equal(PreparedCopyEstimate.Remaining(mine) * 2, progress.Remaining);
    }

    [Theory]
    [InlineData(3, "a few minutes")]
    [InlineData(21, "about 25 minutes")]
    [InlineData(58, "about 1 hour")]
    [InlineData(61, "about 1 hour 10 minutes")]
    [InlineData(185, "about 3 hours 10 minutes")]
    [InlineData(240, "about 4 hours")]
    [InlineData(1500, "about 2 days")]
    public void A_wait_is_said_in_rounded_words(int minutes, string words) =>
        Assert.Equal(words, PreparedCopyEstimate.Describe(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void The_sentence_says_whether_others_come_first()
    {
        var now = new PreparedCopyProgress(PreparedCopyState.Preparing, TimeSpan.FromMinutes(70), 0);
        var later = new PreparedCopyProgress(PreparedCopyState.Queued, TimeSpan.FromMinutes(70), 2);

        Assert.Equal("It is being prepared now and should be ready in about 1 hour 10 minutes.", PreparedCopyEstimate.Sentence(now));
        Assert.StartsWith("2 other titles are being prepared first", PreparedCopyEstimate.Sentence(later), StringComparison.Ordinal);
    }

    // -- argv ----------------------------------------------------------------------------------

    [Fact]
    public void A_pass_converts_the_picture_alone_numbered_and_timed_after_the_kept_pieces()
    {
        var request = new TranscodeRequest(
            "/data/library/Film.mkv", "/data/prepared/id/run", "libx264", "aac", EncoderBackend.Software, false,
            null, null, MaxHeight: 1080, StartSeconds: 30.03)
        {
            VideoOnly = true,
            SegmentStartNumber = 5,
            TimestampOffsetSeconds = 40.03,
            ToneMap = true,
        };

        var args = FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/dri/renderD128");

        // Seeks 15 seconds early and throws those away once decoded, so no frame is lost at the seam.
        Assert.Equal(["15.03", "15"], Values(args, "-ss"));
        Assert.True(args.ToList().IndexOf("-ss") < args.ToList().IndexOf("-i"));
        Assert.True(args.ToList().LastIndexOf("-ss") > args.ToList().IndexOf("-i"));
        Assert.Contains("-an", args);
        Assert.Equal("40.03", After(args, "-output_ts_offset"));
        Assert.Equal("5", After(args, "-start_number"));
        // The pieces go to the pass's folder; the sound is only read, into nothing.
        var manifest = args.ToList().FindIndex(arg => arg.EndsWith("manifest.m3u8", StringComparison.Ordinal));
        Assert.Equal("/data/prepared/id/run/manifest.m3u8", args[manifest].Replace('\\', '/'));
        Assert.Equal(["-map", "0:a:0?", "-c:a", "copy", "-f", "null", "-"], args.Skip(manifest + 1));
        // The offset is an output option: it comes after the input, never before it.
        Assert.True(args.ToList().IndexOf("-output_ts_offset") > args.ToList().IndexOf("-i"));
    }

    [Fact]
    public void A_first_pass_starts_at_the_beginning_and_a_viewers_seek_goes_straight_to_its_place()
    {
        var pass = new TranscodeRequest(
            "/in.mkv", "/out", "libx264", "aac", EncoderBackend.Software, false, null, null) { VideoOnly = true };
        var seek = new TranscodeRequest(
            "/in.mkv", "/out", "libx264", "aac", EncoderBackend.Software, false, 1, null, StartSeconds: 90);

        var first = FfmpegCommand.Transcode(pass, EncoderBackend.Software, 6, "/dev/dri/renderD128");
        Assert.DoesNotContain("-ss", first);
        Assert.EndsWith("manifest.m3u8", first[^1], StringComparison.Ordinal);
        Assert.Equal(["90"], Values(FfmpegCommand.Transcode(seek, EncoderBackend.Software, 6, "/dev/dri/renderD128"), "-ss"));
    }

    [Fact]
    public void A_stream_keeps_its_audio_and_its_own_timeline()
    {
        var request = new TranscodeRequest("/in.mkv", "/out", "libx264", "aac", EncoderBackend.Software, false, 1, null);

        var args = FfmpegCommand.Transcode(request, EncoderBackend.Software, 6, "/dev/dri/renderD128");

        Assert.DoesNotContain("-an", args);
        Assert.DoesNotContain("-output_ts_offset", args);
        Assert.DoesNotContain("-start_number", args);
        Assert.Equal("aac", After(args, "-c:a"));
    }

    [Fact]
    public void The_join_copies_the_picture_and_encodes_the_sound_once_into_a_streamable_mp4()
    {
        var args = FfmpegPreparedCopyAssembler.Arguments(new CopyAssembly(
            "/data/library/Film.mkv", "/data/prepared/id/pieces.ffconcat", "/data/prepared/id/copy.mp4.part",
            AudioStreamIndex: 2, AudioBitrateKbps: 192, AudioChannels: 6, VideoStartSeconds: 0.042));

        Assert.Equal("0.042", After(args, "-itsoffset"));
        Assert.Equal("concat", After(args, "-f"));
        Assert.DoesNotContain("-safe", args); // only bare names beside the list are ever opened
        Assert.Equal(["0:v:0", "1:2"], Values(args, "-map"));
        Assert.Equal("copy", After(args, "-c:v"));
        Assert.Equal("aac", After(args, "-c:a"));
        Assert.Equal("192k", After(args, "-b:a"));
        Assert.Equal("6", After(args, "-ac"));
        Assert.Equal(FfmpegCommand.AacLayoutFilter, After(args, "-af"));
        Assert.Equal("+faststart", After(args, "-movflags"));
        Assert.Equal("/data/prepared/id/copy.mp4.part", args[^1]);
    }

    [Fact]
    public void A_file_with_no_sound_is_joined_without_one()
    {
        var args = FfmpegPreparedCopyAssembler.Arguments(new CopyAssembly("/in.mkv", "/list", "/out", null, 192, null, 0));

        Assert.DoesNotContain("-itsoffset", args);
        Assert.Equal(["0:v:0"], Values(args, "-map"));
        Assert.DoesNotContain("-c:a", args);
    }

    [Theory]
    [InlineData("""{"streams":[{"start_time":"0.042000"}],"format":{"start_time":"0.000000"}}""", 0.042)]
    [InlineData("""{"streams":[{"start_time":"0.000000"}],"format":{"start_time":"-0.010000"}}""", 0.01)]
    [InlineData("""{"streams":[{"start_time":"1.000000"}],"format":{"start_time":"2.000000"}}""", 0)]
    [InlineData("""{"streams":[{"start_time":"999"}],"format":{"start_time":"0"}}""", 60)]
    [InlineData("""{"streams":[]}""", 0)]
    [InlineData("not json", 0)]
    public void Where_the_picture_starts_is_read_off_ffprobe_and_bounded(string json, double expected) =>
        Assert.Equal(expected, FfmpegPreparedCopyAssembler.ParseVideoStart(json), precision: 6);

    // -- plans ---------------------------------------------------------------------------------

    [Fact]
    public void A_copy_is_made_for_what_every_browser_plays_no_taller_than_the_cpu_ceiling()
    {
        var target = PreparedCopyPlans.Target(720);
        Assert.Equal(["mp4"], target.Containers);
        Assert.Equal(["h264"], target.VideoCodecs);
        Assert.Equal(["aac"], target.AudioCodecs);
        Assert.Equal(720, target.MaxHeight);
        Assert.Equal(PreparedCopyPlans.DefaultMaxHeight, PreparedCopyPlans.Target(null).MaxHeight);
        Assert.True(PreparedCopyPlans.Plays(new ClientCapability(["MP4", "webm"], ["H264"], ["AAC", "opus"], null)));
        Assert.False(PreparedCopyPlans.Plays(new ClientCapability(["webm"], ["vp9"], ["opus"], null)));
    }

    [Fact]
    public void A_session_on_a_copy_is_direct_play_and_keeps_why_the_file_needed_converting()
    {
        var original = new PlaybackPlan(
            PlaybackMethod.Transcode,
            [new PlaybackDecision("videoCodec", "h264", "hevc", "fail")],
            ["video codec 'hevc' not supported"],
            EncoderBackend.Software, ["no hardware"], DecodeAccelerated: false, TargetMaxHeight: 1080, ToneMapped: true);

        var plan = PreparedCopyPlans.ForSession(original, Now, "converting it here ran at 0.65x real time");

        Assert.Equal(PlaybackMethod.DirectPlay, plan.Method);
        Assert.True(plan.PreparedCopy);
        Assert.Contains(plan.Decisions, d => d is { Property: "videoCodec", Verdict: "fail" });
        Assert.Contains(plan.Decisions, d => d is { Property: "preparedCopy", Verdict: "ok" });
        Assert.Contains(plan.TranscodeReasons, r => r.EndsWith("0.65x real time", StringComparison.Ordinal));
        Assert.Null(plan.TargetMaxHeight);
        Assert.True(PlaybackPlan.FromJson(plan.ToJson()).PreparedCopy);
    }

    // -- store ---------------------------------------------------------------------------------

    [Fact]
    public void Only_listed_pieces_with_a_duration_and_a_plain_name_are_read_from_a_playlist()
    {
        const string Playlist = """
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXTINF:6.006000,
            seg_000.ts
            #EXTINF:6.006000,
            ../escape.ts
            #EXTINF:nope,
            seg_002.ts
            seg_003.ts
            #EXTINF:5.5,
            seg_004.ts
            """;

        var pieces = PreparedCopyStore.Listed(Playlist).ToList();

        Assert.Equal([new PreparedPiece("seg_000.ts", 6.006), new PreparedPiece("seg_004.ts", 5.5)], pieces);
    }

    [Fact]
    public void A_pass_s_finished_pieces_are_kept_and_the_one_it_was_cut_off_in_is_dropped()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();

        var run = store.PreparePass(id)!;
        WritePass(run, [("seg_000.ts", 6.006), ("seg_001.ts", 6.006)], partial: "seg_002.ts");
        var kept = store.Commit(id);

        Assert.Equal(["seg_000.ts", "seg_001.ts"], kept.Select(p => p.Name));
        Assert.False(Directory.Exists(run));
        Assert.False(File.Exists(Path.Combine(root.CopyDirectory(id), "seg_002.ts")));

        // The next pass starts after them; committing again changes nothing.
        run = store.PreparePass(id)!;
        WritePass(run, [("seg_002.ts", 6.006)], partial: null);
        Assert.Equal(3, store.Commit(id).Count);
        Assert.Equal(3, store.Commit(id).Count);
        Assert.Equal(18.018, store.Commit(id).Sum(p => p.Seconds), precision: 6);
    }

    [Fact]
    public void A_commit_cut_short_after_moving_some_pieces_keeps_them_and_leaves_no_hole()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        var run = store.PreparePass(id)!;
        WritePass(run, [("seg_000.ts", 6), ("seg_001.ts", 6), ("seg_002.ts", 6)], partial: null);
        // The first two were moved up, then the host died before the index was written.
        File.Move(Path.Combine(run, "seg_000.ts"), Path.Combine(root.CopyDirectory(id), "seg_000.ts"));
        File.Move(Path.Combine(run, "seg_001.ts"), Path.Combine(root.CopyDirectory(id), "seg_001.ts"));

        var kept = store.Commit(id);

        Assert.Equal(["seg_000.ts", "seg_001.ts", "seg_002.ts"], kept.Select(p => p.Name));
    }

    [Fact]
    public void A_listed_piece_that_is_gone_ends_what_is_kept_there()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        var run = store.PreparePass(id)!;
        WritePass(run, [("seg_000.ts", 6), ("seg_001.ts", 6), ("seg_002.ts", 6)], partial: null);
        File.Delete(Path.Combine(run, "seg_001.ts"));

        var kept = store.Commit(id);

        // seg_002 follows a hole: keeping it would make the next pass start after film nobody converted.
        Assert.Equal(["seg_000.ts"], kept.Select(p => p.Name));
        Assert.False(File.Exists(Path.Combine(root.CopyDirectory(id), "seg_002.ts")));
    }

    [Fact]
    public void A_piece_the_disk_lost_ends_the_index_there()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        WritePass(store.PreparePass(id)!, [("seg_000.ts", 6), ("seg_001.ts", 6), ("seg_002.ts", 6)], partial: null);
        store.Commit(id);

        File.Delete(Path.Combine(root.CopyDirectory(id), "seg_001.ts"));

        var kept = store.Commit(id);
        Assert.Equal(["seg_000.ts"], kept.Select(p => p.Name));
        // What followed the hole is no longer named, so it goes too: a copy must not skip a stretch of film.
        Assert.False(File.Exists(Path.Combine(root.CopyDirectory(id), "seg_002.ts")));
    }

    [Fact]
    public void Joining_writes_bare_names_and_finishing_leaves_only_the_copy()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        WritePass(store.PreparePass(id)!, [("seg_000.ts", 6), ("seg_001.ts", 4)], partial: null);
        var pieces = store.Commit(id);
        store.MarkVideoDone(id);

        var list = store.WriteJoinList(id, pieces)!;
        Assert.Equal("ffconcat version 1.0\nfile seg_000.ts\nfile seg_001.ts\n", File.ReadAllText(list));
        File.WriteAllBytes(store.PartPath(id)!, new byte[1234]);

        Assert.Equal(1234, store.Finish(id));
        Assert.Equal([PreparedCopyStore.FileName], Directory.EnumerateFileSystemEntries(root.CopyDirectory(id)).Select(Path.GetFileName));
        Assert.Equal(Path.Combine(root.CopyDirectory(id), PreparedCopyStore.FileName), store.FilePath(id));
        Assert.False(store.IsVideoDone(id));
    }

    [Fact]
    public void Only_directories_named_by_an_id_are_listed_and_removing_is_idempotent()
    {
        using var root = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        store.PreparePass(id);
        Directory.CreateDirectory(Path.Combine(root.Path, "not-a-copy"));

        Assert.Equal([id], store.Directories());
        Assert.True(store.Remove(id));
        Assert.False(store.Remove(id));
        Assert.Null(store.FilePath(id));
        Assert.True(Directory.Exists(Path.Combine(root.Path, "not-a-copy")));
    }

    [SymbolicLinkFact]
    public void A_copy_directory_that_is_a_link_is_never_followed()
    {
        using var root = new TempRoot();
        using var elsewhere = new TempRoot();
        var store = root.Store();
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(elsewhere.Path, "precious.txt"), "keep me");
        Directory.CreateSymbolicLink(root.CopyDirectory(id), elsewhere.Path);

        Assert.False(store.Remove(id));
        Assert.Null(store.PreparePass(id));
        Assert.Empty(store.Commit(id));
        Assert.True(File.Exists(Path.Combine(elsewhere.Path, "precious.txt")));
    }

    // -- helpers -------------------------------------------------------------------------------

    private static PreparedCopy Request(double? speed, double duration = 7000, DateTimeOffset? requestedAt = null) =>
        PreparedCopy.Request(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), "slow", duration, speed, requestedAt ?? Now);

    /// <summary>A copy as the worker's claim leaves it: preparing, one attempt counted.</summary>
    private static PreparedCopy Claimed()
    {
        var copy = Request(speed: 0.65);
        ClaimAgain(copy);
        return copy;
    }

    private static void ClaimAgain(PreparedCopy copy)
    {
        // The claim is a conditional update in the database; here it is the same change made by reflection.
        typeof(PreparedCopy).GetProperty(nameof(PreparedCopy.State))!.SetValue(copy, PreparedCopyState.Preparing);
        typeof(PreparedCopy).GetProperty(nameof(PreparedCopy.Attempts))!.SetValue(copy, copy.Attempts + 1);
    }

    private static void WritePass(string run, IReadOnlyList<(string Name, double Seconds)> finished, string? partial)
    {
        var lines = new List<string> { "#EXTM3U", "#EXT-X-PLAYLIST-TYPE:EVENT", "#EXT-X-TARGETDURATION:7" };
        foreach (var (name, seconds) in finished)
        {
            File.WriteAllBytes(Path.Combine(run, name), [0x47]);
            lines.Add(FormattableString.Invariant($"#EXTINF:{seconds:0.000000},"));
            lines.Add(name);
        }

        if (partial is not null)
        {
            File.WriteAllBytes(Path.Combine(run, partial), [0x47]);
        }

        File.WriteAllText(Path.Combine(run, FfmpegCommand.ManifestName), string.Join('\n', lines) + "\n");
    }

    private static string After(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index < args.Count - 1, $"{flag} is missing");
        return args[index + 1];
    }

    private static List<string> Values(IReadOnlyList<string> args, string flag) =>
        [.. args.Select((arg, i) => (arg, i)).Where(p => p.arg == flag && p.i < args.Count - 1).Select(p => args[p.i + 1])];

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cinomni-prepared", Guid.NewGuid().ToString("N"));

        public TempRoot() => Directory.CreateDirectory(Path);

        public PreparedCopyStore Store() =>
            new(new PlaybackOptions { PreparedRoot = Path, TranscodeRoot = Path + "-transcodes" }, NullLogger<PreparedCopyStore>.Instance);

        public string CopyDirectory(Guid id) => System.IO.Path.Combine(Path, id.ToString("D"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
