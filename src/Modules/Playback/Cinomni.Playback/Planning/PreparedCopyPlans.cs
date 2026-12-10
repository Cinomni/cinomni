using System.Globalization;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Planning;

/// <summary>
/// The two plans a prepared copy takes part in: the conversion that makes it, aimed at what every browser
/// plays as it is, and the Direct Play of the finished copy that a session gets instead of a conversion.
/// </summary>
public static class PreparedCopyPlans
{
    /// <summary>How tall a copy is when the operator lifted the CPU ceiling: a copy is for playing everywhere.</summary>
    public const int DefaultMaxHeight = 1080;

    /// <summary>
    /// The client a copy is made for: MP4, H.264 and AAC, which every browser plays without help, no
    /// taller than <paramref name="softwareMaxHeight"/> (or <see cref="DefaultMaxHeight"/>).
    /// </summary>
    public static ClientCapability Target(int? softwareMaxHeight) =>
        new(["mp4"], ["h264"], ["aac"], softwareMaxHeight is > 0 and var height ? height : DefaultMaxHeight);

    /// <summary>Whether a client plays a copy as it is: an MP4 of H.264 and AAC.</summary>
    public static bool Plays(ClientCapability capability) =>
        Supports(capability.Containers, "mp4") && Supports(capability.VideoCodecs, "h264") && Supports(capability.AudioCodecs, "aac");

    /// <summary>
    /// The session's plan for a ready copy: Direct Play of the copy, keeping every decision about the library
    /// file that made a conversion necessary, and saying which copy replaces it and why that copy exists.
    /// </summary>
    /// <param name="viewerChoseQuality">
    /// The viewer asked for a quality below the file's. A copy plays at the size it was prepared at, which is
    /// said rather than left for the viewer to find out: converting the file down instead is what fell behind.
    /// </param>
    /// <param name="streamCrop">The crop the copy was converted with, so the player knows the bars are already gone.</param>
    public static PlaybackPlan ForSession(
        PlaybackPlan original, DateTimeOffset preparedAt, string reason, bool viewerChoseQuality = false, FrameCrop? streamCrop = null)
    {
        var decisions = original.Decisions
            .Append(new PlaybackDecision(
                "preparedCopy", "ready", "ready since " + preparedAt.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture), "ok"))
            .ToList();
        var reasons = original.TranscodeReasons
            .Append("plays the copy prepared ahead of time instead of converting the file now: " + reason)
            .ToList();
        if (viewerChoseQuality)
        {
            reasons.Add("the copy plays at the size it was prepared at; the quality chosen does not apply to it");
        }

        return new PlaybackPlan(
            PlaybackMethod.DirectPlay, decisions, reasons, EncoderBackend.Software, [], DecodeAccelerated: false,
            StreamCrop: streamCrop, PreparedCopy: true);
    }

    private static bool Supports(IReadOnlyList<string> supported, string value) =>
        supported.Any(s => string.Equals(s, value, StringComparison.OrdinalIgnoreCase));
}
