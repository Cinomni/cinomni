using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;

namespace Cinomni.Playback.Application;

/// <summary>
/// Turns cropdetect samples into a verdict on a file's black bars, and a verdict into what a ticket
/// tells the player. Pure. Cropping the wrong rows cuts picture away, so only a plain bar is cropped:
/// the same band at both edges of an axis, at least <see cref="MinimumBarShare"/> of the frame, leaving
/// a shape between <see cref="MinimumAspect"/> and <see cref="MaximumAspect"/>, over the union of most
/// samples (a dark scene only ever widens what another sample showed as picture).
/// </summary>
internal static class PictureAreaRules
{
    internal const int SampleCount = 8;

    /// <summary>A bar narrower than this share of the frame is left alone: 1.85:1 in 16:9 stays whole.</summary>
    internal const double MinimumBarShare = 0.02;

    internal const double MinimumAspect = 1.2;

    internal const double MaximumAspect = 2.8;

    /// <summary>Below this a file is too short to sample, or its duration is not known at all.</summary>
    private const double MinimumDurationSeconds = 30;

    /// <summary>
    /// Points spread between 5% and 95% of the film, clear of logos at the start and credits at the end.
    /// Empty when the duration is unknown or too short to say anything.
    /// </summary>
    public static IReadOnlyList<double> SampleTimes(double? durationSeconds)
    {
        if (durationSeconds is not double duration || !double.IsFinite(duration) || duration < MinimumDurationSeconds)
        {
            return [];
        }

        return [.. Enumerable.Range(0, SampleCount).Select(i => duration * (0.05 + (0.9 * i / (SampleCount - 1))))];
    }

    public static PictureAreaVerdict Decide(int frameWidth, int frameHeight, IReadOnlyList<PixelRect?> samples)
    {
        var valid = samples.OfType<PixelRect>().ToList();
        if (frameWidth <= 0 || frameHeight <= 0 || valid.Count == 0 || valid.Count * 2 < samples.Count)
        {
            return new(PictureAreaOutcome.Undetermined, null, "too-few-samples", valid.Count);
        }

        var left = valid.Min(r => r.X);
        var top = valid.Min(r => r.Y);
        var right = frameWidth - valid.Max(r => r.Right);
        var bottom = frameHeight - valid.Max(r => r.Bottom);

        var vertical = Bars(top, bottom, frameHeight);
        var horizontal = Bars(left, right, frameWidth);
        if (vertical is Axis.Uneven || horizontal is Axis.Uneven)
        {
            // A band at one edge only is picture (a dark sky, a black wall), never a bar on its own.
            return Whole("asymmetric", valid.Count);
        }

        if (vertical is Axis.None && horizontal is Axis.None)
        {
            return Whole("no-bars", valid.Count);
        }

        var area = new PixelRect(
            horizontal is Axis.Bars ? left : 0,
            vertical is Axis.Bars ? top : 0,
            horizontal is Axis.Bars ? frameWidth - left - right : frameWidth,
            vertical is Axis.Bars ? frameHeight - top - bottom : frameHeight);

        var aspect = (double)area.Width / area.Height;
        if (aspect is < MinimumAspect or > MaximumAspect)
        {
            return Whole("implausible-shape", valid.Count);
        }

        var reason = (vertical, horizontal) switch
        {
            (Axis.Bars, Axis.Bars) => "windowbox",
            (Axis.Bars, _) => "letterbox",
            _ => "pillarbox",
        };
        return new(PictureAreaOutcome.Detected, area, reason, valid.Count);
    }

    /// <summary>
    /// The area a ticket carries, as fractions of the frame, or null to show the frame whole: when nothing
    /// was detected, when the file's video no longer has the frame size the verdict was made for, and when
    /// the stream burns a picture subtitle in, which is drawn where the disc put it, often in the bar.
    /// </summary>
    public static PictureAreaView? ForTicket(PictureArea? row, int? streamWidth, int? streamHeight, int? burnedInSubtitle)
    {
        if (burnedInSubtitle is not null
            || Usable(row, streamWidth, streamHeight) is not PixelRect area
            || streamWidth is not int frameWidth
            || streamHeight is not int frameHeight)
        {
            return null;
        }

        return new PictureAreaView(
            Fraction(area.X, frameWidth),
            Fraction(area.Y, frameHeight),
            Fraction(area.Width, frameWidth),
            Fraction(area.Height, frameHeight));
    }

    /// <summary>
    /// The detected picture in the frame's own pixels, when the verdict was made for a frame of the size
    /// the file's video has now; null otherwise. What a conversion may crop the stream to.
    /// </summary>
    public static PixelRect? Usable(PictureArea? row, int? streamWidth, int? streamHeight) =>
        row?.Area is PixelRect area
        && row.FrameWidth is int frameWidth
        && row.FrameHeight is int frameHeight
        && frameWidth == streamWidth
        && frameHeight == streamHeight
            ? area
            : null;

    /// <summary>
    /// What one session is told about the file's bars. A stream a conversion already cropped is shown
    /// whole; with a burned-in subtitle nothing is cropped; a file not looked at yet (no row, or a pending
    /// one) is <see cref="PictureCrop.Pending"/>, unless the session <paramref name="reencodes"/> it: its
    /// own conversion keeps the detector waiting until it ends (<see cref="PictureAreaProcessor"/>), so
    /// that session shows the frame whole and the next one gets the crop. Otherwise the player crops to
    /// the detected picture, or to nothing.
    /// </summary>
    public static PictureCropView Present(
        PictureArea? row, int? streamWidth, int? streamHeight, int? burnedInSubtitle, bool croppedInStream, bool reencodes)
    {
        if (croppedInStream)
        {
            return new PictureCropView(PictureCrop.Stream, null);
        }

        if (burnedInSubtitle is not null)
        {
            return new PictureCropView(PictureCrop.None, null);
        }

        if (row is null || row.State == PictureAreaOutcome.Pending)
        {
            return new PictureCropView(reencodes ? PictureCrop.None : PictureCrop.Pending, null);
        }

        return ForTicket(row, streamWidth, streamHeight, burnedInSubtitle: null) is { } area
            ? new PictureCropView(PictureCrop.Player, area)
            : new PictureCropView(PictureCrop.None, null);
    }

    private static double Fraction(int part, int whole) =>
        Math.Round((double)part / whole, 4, MidpointRounding.AwayFromZero);

    private static PictureAreaVerdict Whole(string reason, int validSamples) =>
        new(PictureAreaOutcome.NoBars, null, reason, validSamples);

    private static Axis Bars(int start, int end, int size)
    {
        var minimum = size * MinimumBarShare;
        var startIsBar = start >= minimum;
        var endIsBar = end >= minimum;
        if (!startIsBar && !endIsBar)
        {
            return Axis.None;
        }

        var tolerance = Math.Max(8, size * 0.01);
        return startIsBar && endIsBar && Math.Abs(start - end) <= tolerance ? Axis.Bars : Axis.Uneven;
    }

    private enum Axis
    {
        None,
        Bars,
        Uneven,
    }
}
