using Cinomni.Playback.Contracts;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Gives a session its slot, taking one back first from a player that has died if there is no other. A player
/// says with every report whether its page is on the screen; there it reports every ten seconds, so one that has
/// said nothing for <see cref="PlaybackOptions.OnScreenSilence"/> is gone: the browser crashed, the device was
/// switched off, the network went away. Nobody is refused because of a stream like that.
/// <para>
/// A page in the background is slowed down or suspended by its browser and cannot be told apart from a dead one,
/// so its slot is never taken this way. It is the sweep's, after the idle timeout, or its own viewer's to end.
/// </para>
/// </summary>
public sealed class StreamSlots(ActiveTranscodes transcodes, SessionUpdates updates, ILogger<StreamSlots> logger)
{
    public async Task<TranscodeAdmission> AdmitAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var admission = transcodes.TryAdmit(sessionId, userId);
            // An account that is full is only helped by one of its own; a full server by anybody's. Each turn
            // takes a stream out of the registry, so this ends.
            if (admission == TranscodeAdmission.Admitted
                || !await ReclaimAsync(admission == TranscodeAdmission.AccountFull ? userId : null, cancellationToken))
            {
                return admission;
            }
        }
    }

    private async Task<bool> ReclaimAsync(Guid? userId, CancellationToken cancellationToken)
    {
        var ended = await transcodes.EndSilentAsync(
            userId,
            sessionId => updates.ApplyAsync(
                sessionId, session => SessionCloser.Close(session, PlaybackEndReason.Idle), cancellationToken));
        if (ended is { } id)
        {
            logger.LogInformation("Closed the transcode of session {SessionId}: its player died and its slot was needed.", id);
        }

        return ended is not null;
    }
}
