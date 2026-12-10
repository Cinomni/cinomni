using Cinomni.Playback.Application;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Cropping the wrong rows cuts picture away, so the rules only crop what is plainly a bar: the same
/// band at both edges, wide enough to matter, leaving a shape a film can have, seen across most samples.
/// </summary>
public sealed class PictureAreaRulesTests
{
    private const int Width = 3840;
    private const int Height = 2160;

    private static readonly PixelRect Scope = new(0, 276, 3840, 1606);

    [Fact]
    public void A_2_39_film_inside_a_16_9_frame_is_letterboxed()
    {
        var verdict = PictureAreaRules.Decide(Width, Height, [Scope, Scope, Scope, Scope, Scope, Scope]);

        Assert.Equal(PictureAreaOutcome.Detected, verdict.Outcome);
        Assert.Equal(Scope, verdict.Area);
        Assert.Equal("letterbox", verdict.Reason);
    }

    [Fact]
    public void A_dark_scene_does_not_shrink_the_picture_the_others_saw()
    {
        // A night shot leaves only a band in the middle above the limit; the union of the samples keeps
        // the whole picture the brighter ones showed.
        PixelRect dark = new(0, 652, 3840, 854);

        var verdict = PictureAreaRules.Decide(Width, Height, [dark, Scope, dark, Scope, null, Scope]);

        Assert.Equal(PictureAreaOutcome.Detected, verdict.Outcome);
        Assert.Equal(Scope, verdict.Area);
    }

    [Fact]
    public void A_four_by_three_picture_inside_a_16_9_frame_is_pillarboxed()
    {
        PixelRect academy = new(480, 0, 2880, 2160);

        var verdict = PictureAreaRules.Decide(Width, Height, [academy, academy, academy, academy]);

        Assert.Equal(PictureAreaOutcome.Detected, verdict.Outcome);
        Assert.Equal(academy, verdict.Area);
        Assert.Equal("pillarbox", verdict.Reason);
    }

    [Fact]
    public void A_frame_the_picture_fills_has_no_bars()
    {
        PixelRect full = new(0, 0, Width, Height);

        var verdict = PictureAreaRules.Decide(Width, Height, [full, full, full, full]);

        Assert.Equal(PictureAreaOutcome.NoBars, verdict.Outcome);
        Assert.Null(verdict.Area);
    }

    [Fact]
    public void Bars_too_thin_to_matter_are_left_alone()
    {
        // 1.85:1 in 16:9 leaves 42 rows at each edge: under 2%, not worth cropping a picture for.
        PixelRect flat = new(0, 42, 3840, 2076);

        var verdict = PictureAreaRules.Decide(Width, Height, [flat, flat, flat, flat]);

        Assert.Equal(PictureAreaOutcome.NoBars, verdict.Outcome);
    }

    [Fact]
    public void A_band_at_only_one_edge_is_not_taken_for_a_bar()
    {
        // Dark sky at the top across every sample is picture, not a bar: bars come in pairs.
        PixelRect lopsided = new(0, 400, 3840, 1760);

        var verdict = PictureAreaRules.Decide(Width, Height, [lopsided, lopsided, lopsided, lopsided]);

        Assert.Equal(PictureAreaOutcome.NoBars, verdict.Outcome);
        Assert.Equal("asymmetric", verdict.Reason);
    }

    [Fact]
    public void A_shape_no_film_has_is_not_cropped_to()
    {
        PixelRect sliver = new(0, 880, 3840, 400);

        var verdict = PictureAreaRules.Decide(Width, Height, [sliver, sliver, sliver, sliver]);

        Assert.Equal(PictureAreaOutcome.NoBars, verdict.Outcome);
        Assert.Equal("implausible-shape", verdict.Reason);
    }

    [Fact]
    public void Too_few_samples_tell_nothing()
    {
        var verdict = PictureAreaRules.Decide(Width, Height, [Scope, null, null, null, null, null]);

        Assert.Equal(PictureAreaOutcome.Undetermined, verdict.Outcome);
        Assert.Equal("too-few-samples", verdict.Reason);
    }

    [Fact]
    public void Samples_are_spread_across_the_film_and_a_short_or_unknown_one_is_not_sampled()
    {
        var times = PictureAreaRules.SampleTimes(7000);

        Assert.Equal(PictureAreaRules.SampleCount, times.Count);
        Assert.Equal(350, times[0], precision: 3);
        Assert.Equal(6650, times[^1], precision: 3);
        Assert.Empty(PictureAreaRules.SampleTimes(null));
        Assert.Empty(PictureAreaRules.SampleTimes(20));
    }

    [Fact]
    public void The_ticket_carries_the_area_as_fractions_of_the_frame()
    {
        var row = PictureArea.Request(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        row.Decide(Width, Height, PictureAreaRules.Decide(Width, Height, [Scope, Scope, Scope, Scope]), DateTimeOffset.UtcNow);

        var view = PictureAreaRules.ForTicket(row, Width, Height, burnedInSubtitle: null);

        Assert.NotNull(view);
        Assert.Equal(0, view.Left);
        Assert.Equal(0.1278, view.Top);
        Assert.Equal(1, view.Width);
        Assert.Equal(0.7435, view.Height);
    }

    [Fact]
    public void The_ticket_leaves_the_frame_whole_when_a_subtitle_is_burned_in_or_the_file_changed()
    {
        // A picture subtitle is drawn where the disc put it, which is often in the bar.
        var row = PictureArea.Request(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        row.Decide(Width, Height, PictureAreaRules.Decide(Width, Height, [Scope, Scope, Scope, Scope]), DateTimeOffset.UtcNow);

        Assert.Null(PictureAreaRules.ForTicket(row, Width, Height, burnedInSubtitle: 3));
        Assert.Null(PictureAreaRules.ForTicket(row, 1920, 1080, burnedInSubtitle: null));
        Assert.Null(PictureAreaRules.ForTicket(null, Width, Height, burnedInSubtitle: null));
        Assert.Null(PictureAreaRules.ForTicket(
            PictureArea.Request(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow), Width, Height, burnedInSubtitle: null));
    }
}
