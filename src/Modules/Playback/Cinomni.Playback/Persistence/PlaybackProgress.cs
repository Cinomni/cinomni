namespace Cinomni.Playback.Persistence;

/// <summary>
/// Resume state for a (user, asset) pair — the "continue watching" record (one
/// upserted row per pair, not history). Applies the resume thresholds:
/// under 5% of the runtime resets to the start, past 90% marks the item watched.
/// <para>
/// <see cref="Played"/> says where the viewer stands <em>now</em>: finished, or part way through. Watching a
/// finished title again and leaving it in the middle makes it resumable again, so the fact that it was once
/// finished lives in <see cref="FinishedAt"/> and <see cref="PlayCount"/>, which a later watch never takes away.
/// </para>
/// </summary>
public sealed class PlaybackProgress
{
    private const double ResumeFloor = 0.05;
    private const double WatchedThreshold = 0.90;

    /// <summary>
    /// Without a runtime there is no share to judge a position by, so it takes this much to be worth resuming:
    /// what a few seconds of looking at a title's opening says nothing about.
    /// </summary>
    public static readonly TimeSpan ResumeFloorWithoutRuntime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a newer session's last write shields the position from an older session's reports. Past it,
    /// the newer session has gone quiet and the older one is the one the viewer is still watching.
    /// </summary>
    public static readonly TimeSpan NewerSessionWindow = TimeSpan.FromMinutes(2);

    public Guid UserId { get; init; }

    public Guid AssetId { get; init; }

    /// <summary>
    /// The catalog work the asset belongs to, so "continue watching" and a per-season watched-flag
    /// lookup are answerable inside the playback schema instead of joining Library for every row.
    /// Nullable because rows written before the series slice have no correlation; the next progress
    /// report stamps them (see <see cref="Correlate"/>).
    /// </summary>
    public Guid? WorkId { get; private set; }

    /// <summary>
    /// The catalog unit the asset plays — the work id for a movie, an episode id for a series file.
    /// <para>
    /// A multi-episode file is one asset serving several units, and
    /// progress is keyed by asset, so this holds the <em>first</em> unit only. Playback of such a file
    /// always starts at the beginning: <c>PlaybackTicket.ResumePositionTicks</c> is a single offset into
    /// one file and cannot express "play episode 2 of this file". Per-episode offsets are explicitly
    /// deferred — solving them needs start/end offsets on the session, not another column here.
    /// </para>
    /// </summary>
    public Guid? UnitId { get; private set; }

    public long PositionTicks { get; private set; }

    /// <summary>
    /// The runtime the player last reported, so a resume position can be shown as a share of the whole.
    /// 0 until a report carries one; a report without one keeps the last known value.
    /// </summary>
    public long DurationTicks { get; private set; }

    /// <summary>Whether the viewer is, right now, past the end of the title: watched to the end or marked watched.</summary>
    public bool Played { get; private set; }

    /// <summary>How many times the viewer finished the title. A watch that is left half way never takes one away.</summary>
    public int PlayCount { get; private set; }

    /// <summary>When the viewer last finished the title; kept while a later watch is under way.</summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    public int? AudioStreamIndex { get; private set; }

    public int? SubtitleStreamIndex { get; private set; }

    /// <summary>
    /// The viewer picked the subtitle state of this file themselves, so a missing
    /// <see cref="SubtitleStreamIndex"/> means "off" rather than "never chose".
    /// </summary>
    public bool SubtitleChoiceMade { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The session whose report wrote this row last, and when that session began.</summary>
    public Guid? LastSessionId { get; private set; }

    public DateTimeOffset? LastSessionStartedAt { get; private set; }

    /// <summary>The client's own counter of the last report applied from <see cref="LastSessionId"/>, when it sends one.</summary>
    public long? LastReportSequence { get; private set; }

    /// <summary>
    /// Whether a viewer picking up this title would be offered "Resume": a position part way in, not finished.
    /// The server decides it so no client keeps a threshold of its own.
    /// </summary>
    public bool Resumable => IsResumable(Played, PositionTicks, DurationTicks);

    public static bool IsResumable(bool played, long positionTicks, long durationTicks) =>
        !played
        && positionTicks > 0
        && (durationTicks > 0 || positionTicks >= ResumeFloorWithoutRuntime.Ticks);

    public static PlaybackProgress Create(Guid userId, Guid assetId, DateTimeOffset now) => new()
    {
        UserId = userId,
        AssetId = assetId,
        UpdatedAt = now,
    };

    /// <summary>
    /// Whether a report must be left out because it would move the position back: it repeats or precedes
    /// one already applied from the same session (by the client's counter), or it comes from a session that
    /// began before the one that wrote the row, which wrote very recently. Two devices on one title both
    /// report; the newest session is the one the viewer is at, and an old one's late report is not them.
    /// </summary>
    public bool IsStale(Guid sessionId, DateTimeOffset sessionStartedAt, long? sequence, DateTimeOffset now)
    {
        if (LastSessionId is not { } last)
        {
            return false;
        }

        if (last == sessionId)
        {
            return sequence is { } seq && LastReportSequence is { } applied && seq <= applied;
        }

        return LastSessionStartedAt is { } lastStarted
            && lastStarted > sessionStartedAt
            && now - UpdatedAt < NewerSessionWindow;
    }

    /// <summary>
    /// Records the latest position, applying the resume thresholds. A position under the floor resets
    /// to 0 (start over); past the watched threshold flags the item as played. A position part way in on a
    /// title that was finished makes it unfinished again — the viewer is watching it again — while a few
    /// seconds of its opening leave it as it was.
    /// </summary>
    public void Record(
        long positionTicks,
        long durationTicks,
        int? audioStreamIndex,
        int? subtitleStreamIndex,
        DateTimeOffset now,
        Guid? sessionId = null,
        DateTimeOffset? sessionStartedAt = null,
        long? sequence = null)
    {
        if (sessionId is { } session)
        {
            LastSessionId = session;
            LastSessionStartedAt = sessionStartedAt;
            LastReportSequence = sequence;
        }

        AudioStreamIndex = audioStreamIndex;
        SubtitleStreamIndex = subtitleStreamIndex;
        UpdatedAt = now;
        if (durationTicks > 0)
        {
            DurationTicks = durationTicks;
        }

        // Without a runtime there is no share to judge by: the position is kept as reported, so the title
        // still resumes, and nothing is marked played or unplayed.
        if (durationTicks <= 0)
        {
            if (!Played)
            {
                PositionTicks = Math.Max(0, positionTicks);
            }

            return;
        }

        var ratio = (double)positionTicks / durationTicks;
        if (ratio >= WatchedThreshold)
        {
            Played = true;
            FinishedAt ??= now;
            PositionTicks = Math.Max(0, positionTicks);
            return;
        }

        if (ratio < ResumeFloor)
        {
            // Under the floor, "start over". On a finished title that is the opening of another watch: not
            // yet a reason to call it unfinished.
            if (!Played)
            {
                PositionTicks = 0;
            }

            return;
        }

        Played = false;
        PositionTicks = Math.Max(0, positionTicks);
    }

    /// <summary>
    /// The viewer says whether they have watched this title. Idempotent: saying it again changes nothing,
    /// not even the time. Watched starts the next play from the beginning; unwatched forgets the position
    /// and keeps the count of times finished, which is history.
    /// </summary>
    public void SetPlayed(bool played, DateTimeOffset now)
    {
        if (played)
        {
            if (Played)
            {
                return;
            }

            Played = true;
            PositionTicks = 0;
            PlayCount += 1;
            FinishedAt = now;
            UpdatedAt = now;
            return;
        }

        if (!Played && PositionTicks == 0)
        {
            return;
        }

        Played = false;
        PositionTicks = 0;
        UpdatedAt = now;
    }

    /// <summary>
    /// Remembers the viewer's own choice of subtitles for this file (null: off), so that off is told apart
    /// from never having chosen.
    /// </summary>
    public void RememberSubtitle(int? subtitleStreamIndex)
    {
        SubtitleStreamIndex = subtitleStreamIndex;
        SubtitleChoiceMade = true;
    }

    /// <summary>Remembers the audio track the viewer picked for this file.</summary>
    public void RememberAudio(int? audioStreamIndex) => AudioStreamIndex = audioStreamIndex;

    /// <summary>
    /// Stamps the catalog correlation the row was created without. Idempotent and never destructive: a
    /// row already correlated keeps its values, and an unknown (empty) id is ignored, so a redelivered
    /// report cannot blank a correlation the first one established.
    /// </summary>
    public void Correlate(Guid? workId, Guid? unitId)
    {
        if (WorkId is null && workId is { } work && work != Guid.Empty)
        {
            WorkId = work;
        }

        if (UnitId is null && unitId is { } unit && unit != Guid.Empty)
        {
            UnitId = unit;
        }
    }

    /// <summary>Counts a completed watch (session reached the end / was stopped as watched).</summary>
    public void CountPlay(DateTimeOffset now)
    {
        PlayCount += 1;
        Played = true;
        FinishedAt = now;
        UpdatedAt = now;
    }
}
