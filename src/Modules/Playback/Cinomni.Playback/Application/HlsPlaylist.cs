using System.Globalization;
using System.Text;

namespace Cinomni.Playback.Application;

/// <summary>
/// Rewrites an HLS media playlist as a player needs it: starting at its beginning and, where the player
/// cannot send a header, with every segment it names carrying the playlist's own query token.
/// </summary>
/// <remarks>
/// A browser that plays HLS natively (Safari) fetches the playlist from the URL it was given, with
/// <c>?access_token=</c>, and then each segment from the relative name the playlist lists — without the
/// query. Every segment was refused and the stream never started. hls.js is unaffected: it sends the
/// header. The token put here is the one the request already authenticated with, on the same route,
/// so no URL ends up carrying anything it did not already carry.
/// </remarks>
internal static class HlsPlaylist
{
    private const string Header = "#EXTM3U";
    private const string StartTag = "#EXT-X-START:";

    /// <summary>
    /// Says that the video starts at its beginning. While FFmpeg is still writing it the playlist has no
    /// end, and to a player that is a live broadcast, joined near its last segment: a film that is only
    /// remuxed is written far faster than it plays, and began minutes in.
    /// </summary>
    public static string StartAtTheBeginning(string playlist) =>
        playlist.StartsWith(Header, StringComparison.Ordinal) && !playlist.Contains(StartTag, StringComparison.Ordinal)
            ? $"{Header}\n{StartTag}TIME-OFFSET=0,PRECISE=YES{playlist[Header.Length..]}"
            : playlist;

    public static string CarryQueryToken(string playlist, string token)
    {
        var query = "?access_token=" + Uri.EscapeDataString(token);
        var builder = new StringBuilder(playlist.Length + 64);
        using var reader = new StringReader(playlist);
        while (reader.ReadLine() is { } line)
        {
            // A URI line is any non-blank line that is not a tag or comment. Only the bare names this
            // server writes are rewritten; anything else is passed through untouched. A fragmented-MP4
            // stream also names its init segment inside a tag, which needs the token just the same.
            builder.Append(IsSegmentName(line) ? line + query : WithTokenedMap(line, query)).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// How much of the video the playlist already lists, in seconds: the sum of its segment durations.
    /// FFmpeg appends a segment only once it is written, so this is how far the encoder has got. A line
    /// that does not read as a duration is skipped rather than trusted.
    /// </summary>
    public static double EncodedSeconds(string playlist)
    {
        const string Tag = "#EXTINF:";
        var total = 0.0;
        using var reader = new StringReader(playlist);
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith(Tag, StringComparison.Ordinal))
            {
                continue;
            }

            var value = line.AsSpan(Tag.Length);
            var comma = value.IndexOf(',');
            if (comma >= 0)
            {
                value = value[..comma];
            }

            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) && seconds > 0)
            {
                total += seconds;
            }
        }

        return total;
    }

    /// <summary>
    /// Whether a player that starts at <paramref name="seconds"/> with this playlist has something to play until it
    /// has read it again. It asks no sooner than the longest segment lasts, and a busy server takes a while to
    /// answer. With less, the picture stops at the end of what was listed, although more of the stream has been
    /// written since.
    /// </summary>
    public static bool ReachesPast(string playlist, double seconds)
    {
        const string LongestTag = "#EXT-X-TARGETDURATION:";
        if (playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            return true;
        }

        var longest = playlist.Split('\n')
            .Where(line => line.StartsWith(LongestTag, StringComparison.Ordinal))
            .Select(line => double.TryParse(line.AsSpan(LongestTag.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0)
            .FirstOrDefault();
        return longest > 0 && EncodedSeconds(playlist) >= seconds + longest + SlowAnswerSeconds;
    }

    /// <summary>
    /// How long the playlist may take to be answered without the picture stopping. Of some sixty answers from a
    /// server with several times more work than processors, all but one came within this.
    /// </summary>
    private const double SlowAnswerSeconds = 4;

    private const string InitMap = "#EXT-X-MAP:URI=\"init.mp4\"";

    private static bool IsSegmentName(string line) =>
        line.Length > 0
        && !line.StartsWith('#')
        && (line.EndsWith(".ts", StringComparison.Ordinal) || line.EndsWith(".m4s", StringComparison.Ordinal))
        && line.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>The init-segment tag with the token on its URI; any other line unchanged.</summary>
    private static string WithTokenedMap(string line, string query) =>
        line == InitMap ? $"#EXT-X-MAP:URI=\"init.mp4{query}\"" : line;
}
