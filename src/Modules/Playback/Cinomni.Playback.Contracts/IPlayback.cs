using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;

namespace Cinomni.Playback.Contracts;

/// <summary>
/// Write surface of the Playback module. Requesting playback plans the delivery (explainable) and
/// opens a session; progress reports advance it and persist the resume position; stopping ends it.
/// All are keyed by the session/(user,asset) so they are safe to retry.
/// </summary>
public interface IPlaybackSessionCommands
{
    /// <summary>
    /// Plans how to deliver <paramref name="assetId"/> to a client with the given capabilities
    /// (DirectPlay/Remux/Transcode, explained), opens a session and returns the ticket. Fails if the
    /// asset is unknown, or if <paramref name="preferences"/> names a track or quality the file does
    /// not have. <paramref name="continues"/> is the viewer's session this one takes over from: it is ended
    /// first, so it never stands in the way of its own replacement.
    /// </summary>
    Task<Result<PlaybackTicket>> RequestPlaybackAsync(
        Viewer viewer,
        Guid assetId,
        ClientCapability capability,
        PlaybackPreferences? preferences = null,
        CancellationToken cancellationToken = default,
        PlaybackContinuation? continues = null);

    /// <summary>
    /// Reports the client's position (and pause state) for a session: advances the finite-state
    /// machine, persists the resume position with thresholds, and completes the session past 90%.
    /// <paramref name="sequence"/> is the client's own counter, rising with every report of the session: a report
    /// that repeats or precedes one already applied is left out, and so is one from a session older than the
    /// one that wrote the position a moment ago.
    /// No-op for a session that is not the viewer's or already terminal. Access to the title is checked
    /// again on every report: a viewer who may no longer see it has the session closed instead.
    /// <paramref name="isHidden"/> says whether the player's page is out of sight, where a browser slows it down
    /// or suspends it; null when the client does not say.
    /// </summary>
    /// <returns>
    /// False when the viewer's stream is over, although nothing went wrong with it: the player was silent for too
    /// long, or it was ended from elsewhere. The position is kept all the same. A player that wants to go on asks
    /// for a new session.
    /// </returns>
    Task<bool> ReportProgressAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        long positionTicks,
        long durationTicks,
        bool isPaused,
        CancellationToken cancellationToken = default,
        long? sequence = null,
        bool? isHidden = null);

    /// <summary>
    /// Records that the viewer switched subtitles in the player (null: off), so the next session of the
    /// title starts with them. False — and nothing changes — when the session is not the viewer's, or the
    /// index names no subtitle stream of the file.
    /// </summary>
    Task<bool> ChooseSubtitleAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        int? subtitleStreamIndex,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Says the viewer has (or has not) watched these files, all or nothing and the same answer when repeated.
    /// Returns the resulting state of each file the viewer may see; one they may not, or that does not exist, is
    /// left out and changes nothing. The last action wins: a session still open on the file keeps reporting, and its
    /// next report counts as the viewer's later word.
    /// </summary>
    Task<IReadOnlyList<PlaybackProgressView>> SetPlayedAsync(
        Viewer viewer,
        IReadOnlyList<Guid> assetIds,
        bool played,
        CancellationToken cancellationToken = default);

    /// <summary>Takes files out of the viewer's history: their position, watched flag and count are forgotten. Idempotent.</summary>
    Task RemoveFromHistoryAsync(Guid userId, IReadOnlyList<Guid> assetIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the viewer's playback settings. Fails with <c>playback.invalid_setting</c> when a language is not a
    /// language code.
    /// </summary>
    Task<Result> SaveSettingsAsync(Guid userId, PlaybackSettingsView settings, CancellationToken cancellationToken = default);

    /// <summary>Ends a session (client stopped). No-op if it is not the user's or already terminal.</summary>
    Task StopPlaybackAsync(Guid userId, PlaybackSessionId sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends one of the viewer's own streams from another of their devices. The same as a stop, except that the
    /// player it is taken from does not get it back by itself. No-op if it is not the user's or already terminal.
    /// </summary>
    Task EndStreamAsync(Guid userId, PlaybackSessionId sessionId, CancellationToken cancellationToken = default);
}

/// <summary>Read model of playback sessions and resume progress.</summary>
public interface IPlaybackQuery
{
    /// <summary>
    /// A session, scoped to the user who owns it — another account's session reads as missing, the same
    /// answer the stream endpoints give. Installations are multi-account, so a session id is not a capability.
    /// A session of a title the viewer may no longer see reads as missing too.
    /// </summary>
    Task<PlaybackSessionDetail?> GetSessionAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The viewer's own streams that take up one of the conversions the server or the account may run, the one
    /// started last first. Never anybody else's, whoever asks.
    /// </summary>
    Task<IReadOnlyList<HeldStreamView>> GetHeldStreamsAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The viewer's own resume state for one file. A file of a title the viewer may not see, and a row
    /// written before progress knew its work (nothing to check access against), read as absent for anyone
    /// but an administrator.
    /// </summary>
    Task<PlaybackProgressView?> GetProgressAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resume state for many assets in one round trip. The per-episode UI needs the watched flag of a
    /// whole season to render one page; asking per episode is an N+1 on the view that renders most
    /// often. Assets with no progress are simply absent from the result — an empty request returns
    /// an empty list.
    /// </summary>
    Task<IReadOnlyList<PlaybackProgressView>> GetProgressForAssetsAsync(
        Viewer viewer,
        IReadOnlyList<Guid> assetIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// "Continue watching": the viewer's started, unfinished items, most recently watched first, at most
    /// <paramref name="limit"/> of them. A row whose title the viewer may no longer see is left out, as is a
    /// row written before progress was correlated with its work — there is nothing to check access against.
    /// </summary>
    Task<IReadOnlyList<PlaybackProgressView>> GetInProgressAsync(
        Viewer viewer,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The next episode of a series the user should watch: the first one in season/episode order that
    /// has a playable asset and is not yet watched. Returns null for a movie, for an unknown work, and
    /// when every playable episode has been watched — and for a work the viewer may not see, exactly as
    /// for one that does not exist, so the answer is no oracle for a hidden title's episodes.
    /// </summary>
    Task<NextUpView?> GetNextUpAsync(Viewer viewer, Guid workId, CancellationToken cancellationToken = default);

    /// <summary>
    /// What comes after this file: the next episode in order that has a playable file, finished or not, never
    /// the one the same file covers, and specials only after specials. Null for a film, the last episode, and a
    /// title the viewer may not see — the same answer as for one that does not exist.
    /// </summary>
    Task<NextUpView?> GetNextAfterAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// What comes before this file, on the same terms as <see cref="GetNextAfterAsync"/>: the previous episode
    /// with a playable file, never the one the same file covers, specials only before specials. Null for a film,
    /// the first episode, and a title the viewer may not see.
    /// </summary>
    Task<NextUpView?> GetPreviousBeforeAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default);

    /// <summary>
    /// "Continue watching" with the episode named: one tile per work, a series whose last episode was
    /// finished carried by its next one. Reads a bounded number of works whatever the viewer has watched.
    /// </summary>
    Task<IReadOnlyList<ContinueWatchingView>> GetContinueWatchingAsync(
        Viewer viewer, int limit, CancellationToken cancellationToken = default);

    /// <summary>The viewer's history, newest first, only titles they may see. <paramref name="cursor"/> comes from the previous page.</summary>
    Task<HistoryPage> GetHistoryAsync(Viewer viewer, int limit, string? cursor, CancellationToken cancellationToken = default);

    /// <summary>Where the viewer stands on each of these works, for badges on a page of cards, in one read. Works they may not see are left out.</summary>
    Task<IReadOnlyList<WorkWatchState>> GetWatchStatesAsync(
        Viewer viewer, IReadOnlyList<Guid> workIds, CancellationToken cancellationToken = default);

    /// <summary>The viewer's playback settings; the defaults, with <see cref="PlaybackSettingsView.Saved"/> false, until they save.</summary>
    Task<PlaybackSettingsView> GetSettingsAsync(Guid userId, CancellationToken cancellationToken = default);
}
