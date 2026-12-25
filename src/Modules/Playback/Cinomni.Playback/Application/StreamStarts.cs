using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;

namespace Cinomni.Playback.Application;

/// <summary>Where in the file a stream begins, in seconds.</summary>
/// <param name="Seconds">What the stream's own zero is in the file; the player adds it to everything it shows.</param>
/// <param name="ReadFromSeconds">Where FFmpeg begins to read to get there, when that is not for it to find out.</param>
public sealed record StreamStart(double Seconds, double? ReadFromSeconds = null)
{
    public static StreamStart Beginning { get; } = new(0);

    public long Ticks => TimeSpan.FromSeconds(Seconds).Ticks;
}

/// <summary>
/// Decides how far into the file a stream for a viewer's place begins. A conversion starts exactly there. A
/// repackage starts at the keyframe before it, because it copies the picture; without that, the player waits for
/// everything before the place to be copied first. A file played as it is, or one repackaged whose keyframe cannot
/// be told, starts at its beginning and the player seeks.
/// <para>
/// A transport or program stream has no index of its keyframes. Asked for a place in one, FFmpeg begins at
/// whatever frame is nearest and can show nothing until the next keyframe: up to ten seconds of one still
/// picture, or of a broken one, under a sound that goes on. There the keyframe is found first and FFmpeg is told
/// to begin reading a little before it.
/// </para>
/// </summary>
public sealed class StreamStarts(IKeyframeLocator keyframes)
{
    /// <summary>
    /// How long before the keyframe reading begins. A seek lands on the frame stored nearest, give or take the few
    /// that are stored out of order, and must not land after the keyframe; what is read before it is thrown away.
    /// </summary>
    private const double Lead = 1;

    /// <summary>The same when no keyframe was found: past the longest distance between them the common encoders use.</summary>
    private const double UnknownLead = 15;

    /// <summary>A copy begins with the first keyframe stored at or after its start, so the start is put just before it.</summary>
    private const double JustBefore = 0.01;

    public async Task<StreamStart> FindAsync(
        PlaybackMethod method, string path, long placeTicks, CancellationToken cancellationToken = default)
    {
        if (placeTicks <= 0 || method == PlaybackMethod.DirectPlay)
        {
            return StreamStart.Beginning;
        }

        var place = TimeSpan.FromTicks(placeTicks).TotalSeconds;
        if (method == PlaybackMethod.Remux)
        {
            return RepackagedFrom(await keyframes.BeforeAsync(path, place, cancellationToken));
        }

        if (!HasNoIndex(PlaybackSourceReader.ContainerOf(path)))
        {
            return new StreamStart(place);
        }

        return await keyframes.BeforeAsync(path, place, cancellationToken) switch
        {
            { StoredAtSeconds: { } storedAt } => new StreamStart(place, Math.Max(0, storedAt - Lead)),
            { } => new StreamStart(place), // it has an index after all, whatever its name says
            null => new StreamStart(place, Math.Max(0, place - UnknownLead)),
        };
    }

    private static StreamStart RepackagedFrom(Keyframe? keyframe) => keyframe switch
    {
        null => StreamStart.Beginning,
        { StoredAtSeconds: null } => new StreamStart(keyframe.Seconds),
        { StoredAtSeconds: <= JustBefore } => StreamStart.Beginning,
        // The sound begins where the keyframe is stored, a moment before it is shown, and with it the stream.
        { StoredAtSeconds: { } storedAt } => new StreamStart(storedAt - JustBefore, Math.Max(0, storedAt - Lead)),
    };

    private static bool HasNoIndex(string container) =>
        container is "mpegts" or "m2ts" or "mts" or "m2t" or "mpg" or "mpeg" or "vob";
}
