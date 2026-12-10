using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Persistence;

/// <summary>Where finding a file's picture area stands. Persisted as text.</summary>
public enum PictureAreaOutcome
{
    /// <summary>Asked for and not yet looked at.</summary>
    Pending = 0,

    /// <summary>The file carries black bars; <see cref="PictureArea.Area"/> is the picture inside them.</summary>
    Detected = 1,

    /// <summary>The picture fills the frame, or nothing in it was plainly a bar. Shown whole.</summary>
    NoBars = 2,

    /// <summary>It could not be told: too few samples read, no duration, no FFmpeg. Shown whole.</summary>
    Undetermined = 3,
}

/// <summary>What the rules made of a file's samples, with one fixed word for why.</summary>
public sealed record PictureAreaVerdict(PictureAreaOutcome Outcome, PixelRect? Area, string Reason, int ValidSamples);

/// <summary>
/// The part of one file's frame that is picture, when the file carries black bars inside it — a 2.39:1
/// film encoded in a 16:9 frame, say. The player crops to it so the film fills the window the way it
/// would have without the bars. One row per Library version, owned by Playback because only playback
/// presents it; it is a fact about the file and never changes once decided.
/// <para>
/// Only numbers and fixed reason words are stored: nothing FFmpeg wrote, and never the path.
/// </para>
/// </summary>
public sealed class PictureArea
{
    private PictureArea()
    {
    }

    public Guid VersionId { get; private set; }

    public Guid AssetId { get; private set; }

    public PictureAreaOutcome State { get; private set; }

    public string? Reason { get; private set; }

    public int? FrameWidth { get; private set; }

    public int? FrameHeight { get; private set; }

    public int? AreaX { get; private set; }

    public int? AreaY { get; private set; }

    public int? AreaWidth { get; private set; }

    public int? AreaHeight { get; private set; }

    public int ValidSamples { get; private set; }

    /// <summary>Claims taken on this row, each one a pass that started. Bounds the retries.</summary>
    public int Attempts { get; private set; }

    /// <summary>When a worker took the row; null while it waits its turn.</summary>
    public DateTimeOffset? ClaimedAt { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>
    /// When a viewer first started playing the file while it was still pending; null while nobody has.
    /// Such a file is looked at before the rest of the queue, so its session can still be cropped.
    /// </summary>
    public DateTimeOffset? WantedAt { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary>The picture inside the bars, in the frame's own pixels; null unless <see cref="PictureAreaOutcome.Detected"/>.</summary>
    public PixelRect? Area => State == PictureAreaOutcome.Detected
        && AreaX is int x && AreaY is int y && AreaWidth is int width && AreaHeight is int height
            ? new PixelRect(x, y, width, height)
            : null;

    public static PictureArea Request(Guid versionId, Guid assetId, DateTimeOffset now) => new()
    {
        VersionId = versionId,
        AssetId = assetId,
        State = PictureAreaOutcome.Pending,
        RequestedAt = now,
    };

    /// <summary>Records the verdict for a frame of this size. Final: a file does not change its picture.</summary>
    public void Decide(int frameWidth, int frameHeight, PictureAreaVerdict verdict, DateTimeOffset now)
    {
        State = verdict.Outcome;
        Reason = verdict.Reason;
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
        AreaX = verdict.Area?.X;
        AreaY = verdict.Area?.Y;
        AreaWidth = verdict.Area?.Width;
        AreaHeight = verdict.Area?.Height;
        ValidSamples = verdict.ValidSamples;
        ClaimedAt = null;
        DecidedAt = now;
    }
}
