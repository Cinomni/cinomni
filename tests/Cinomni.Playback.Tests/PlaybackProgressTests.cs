using Cinomni.Playback.Persistence;

namespace Cinomni.Playback.Tests;

/// <summary>Pure unit tests for the per-(user,asset) resume progress thresholds.</summary>
public sealed class PlaybackProgressTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const long Duration = 1000;

    private static PlaybackProgress New() => PlaybackProgress.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

    [Fact]
    public void Below_the_floor_resets_to_the_start()
    {
        var progress = New();

        progress.Record(30, Duration, audioStreamIndex: 1, subtitleStreamIndex: null, Now); // 3% < 5%

        Assert.Equal(0, progress.PositionTicks);
        Assert.False(progress.Played);
    }

    [Fact]
    public void In_the_middle_stores_the_position()
    {
        var progress = New();

        progress.Record(400, Duration, 1, null, Now); // 40%

        Assert.Equal(400, progress.PositionTicks);
        Assert.False(progress.Played);
    }

    [Fact]
    public void Past_the_threshold_marks_watched()
    {
        var progress = New();

        progress.Record(950, Duration, 1, null, Now); // 95% > 90%

        Assert.True(progress.Played);
    }

    [Fact]
    public void CountPlay_increments_and_marks_watched()
    {
        var progress = New();

        progress.CountPlay(Now);
        progress.CountPlay(Now);

        Assert.Equal(2, progress.PlayCount);
        Assert.True(progress.Played);
    }

    [Fact]
    public void Record_stores_the_reported_duration()
    {
        var progress = New();

        progress.Record(400, Duration, 1, null, Now);

        Assert.Equal(Duration, progress.DurationTicks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_report_without_a_duration_keeps_the_last_known_one(long reported)
    {
        var progress = New();
        progress.Record(400, Duration, 1, null, Now);

        progress.Record(500, reported, 1, null, Now);

        Assert.Equal(Duration, progress.DurationTicks);
    }

    [Fact]
    public void Record_keeps_the_selected_tracks()
    {
        var progress = New();

        progress.Record(400, Duration, audioStreamIndex: 2, subtitleStreamIndex: 3, Now);

        Assert.Equal(2, progress.AudioStreamIndex);
        Assert.Equal(3, progress.SubtitleStreamIndex);
    }

    [Fact]
    public void Watching_a_finished_title_again_and_leaving_it_in_the_middle_makes_it_resumable_and_keeps_the_count()
    {
        var progress = New();
        progress.Record(950, Duration, 1, null, Now);
        progress.CountPlay(Now);

        progress.Record(400, Duration, 1, null, Now.AddDays(1));

        Assert.False(progress.Played);
        Assert.True(progress.Resumable);
        Assert.Equal(400, progress.PositionTicks);
        Assert.Equal(1, progress.PlayCount);
        Assert.Equal(Now, progress.FinishedAt);
    }

    [Fact]
    public void The_opening_of_another_watch_does_not_unfinish_a_finished_title()
    {
        var progress = New();
        progress.Record(950, Duration, 1, null, Now);
        progress.CountPlay(Now);

        progress.Record(20, Duration, 1, null, Now.AddDays(1)); // 2%: under the floor

        Assert.True(progress.Played);
        Assert.Equal(950, progress.PositionTicks);
    }

    [Fact]
    public void A_report_without_a_runtime_never_changes_whether_a_title_is_finished()
    {
        var progress = New();
        progress.CountPlay(Now);

        progress.Record(5_000_000, 0, 1, null, Now);

        Assert.True(progress.Played);
    }

    [Theory]
    [InlineData(false, 0, 0, false)]
    [InlineData(false, 400, 1000, true)]
    [InlineData(true, 400, 1000, false)]
    [InlineData(false, 100_000_000, 0, false)] // 10 s with no runtime: not worth resuming
    [InlineData(false, 400_000_000, 0, true)] // 40 s with no runtime
    public void Resumable_is_decided_here(bool played, long position, long duration, bool expected) =>
        Assert.Equal(expected, PlaybackProgress.IsResumable(played, position, duration));

    [Fact]
    public void Marking_watched_twice_changes_nothing_the_second_time_and_unwatched_keeps_the_count()
    {
        var progress = New();
        progress.Record(400, Duration, 1, null, Now);

        progress.SetPlayed(true, Now.AddMinutes(1));
        progress.SetPlayed(true, Now.AddMinutes(2));
        progress.SetPlayed(false, Now.AddMinutes(3));

        Assert.False(progress.Played);
        Assert.Equal(0, progress.PositionTicks);
        Assert.Equal(1, progress.PlayCount);
        Assert.Equal(Now.AddMinutes(1), progress.FinishedAt);
    }

    [Fact]
    public void A_report_from_an_older_session_is_stale_only_while_the_newer_one_is_writing()
    {
        var progress = New();
        var newer = Guid.NewGuid();
        var newerStart = Now;
        progress.Record(500, Duration, 1, null, Now, newer, newerStart, sequence: 3);

        Assert.True(progress.IsStale(Guid.NewGuid(), Now.AddMinutes(-5), null, Now.AddSeconds(30)));
        Assert.False(progress.IsStale(Guid.NewGuid(), Now.AddMinutes(-5), null, Now.AddMinutes(3)));
        Assert.False(progress.IsStale(Guid.NewGuid(), Now.AddSeconds(5), null, Now.AddSeconds(30))); // a newer session
        Assert.True(progress.IsStale(newer, newerStart, 3, Now.AddSeconds(5))); // repeat
        Assert.True(progress.IsStale(newer, newerStart, 2, Now.AddSeconds(5))); // overtaken
        Assert.False(progress.IsStale(newer, newerStart, 4, Now.AddSeconds(5)));
        Assert.False(progress.IsStale(newer, newerStart, null, Now.AddSeconds(5))); // no counter: arrival order
    }
}
