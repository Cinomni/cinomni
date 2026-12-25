using Cinomni.Kernel.Messaging;

namespace Cinomni.Playback.Messaging;

/// <summary>Stable registered names of the Playback commands.</summary>
public static class PlaybackCommandNames
{
    public const string PurgeSessions = "playback.purge-sessions";
    public const string RequestPictureArea = "playback.request-picture-area";
    public const string EndAccountSessions = "playback.end-account-sessions";
}

/// <summary>
/// Ages finished playback sessions out with their transcode jobs. Parameterless — the scheduler
/// constructs it and the window is deployment configuration.
/// </summary>
public sealed record PurgePlaybackSessionsCommand : ICommand;

/// <summary>
/// Asks for a file's picture area to be found (⇠ Library's <c>MediaAssetRegistered</c>), so a film that
/// carries black bars is cropped from its first play rather than its second. It only records the
/// request; Playback's own worker does the FFmpeg work, off the shared command worker.
/// </summary>
public sealed record RequestPictureAreaCommand(Guid AssetId, Guid VersionId) : ICommand;

/// <summary>
/// Ends every playback session an account has open, with the reason <c>AccessRevoked</c> (⇠ Identity's
/// <c>AccountAccessRevoked</c>): the account was disabled, recovered by somebody else or signed out
/// everywhere, and what it was watching stops now rather than when the next segment is asked for.
/// </summary>
public sealed record EndAccountSessionsCommand(Guid UserId) : ICommand;
