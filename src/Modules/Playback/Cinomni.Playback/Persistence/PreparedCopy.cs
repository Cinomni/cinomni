using Cinomni.Kernel.Identifiers;

namespace Cinomni.Playback.Persistence;

/// <summary>Where a prepared copy stands. Persisted as text.</summary>
public enum PreparedCopyState
{
    /// <summary>Asked for, waiting its turn. Any video already converted by an earlier pass is kept.</summary>
    Queued = 1,

    /// <summary>A worker is converting it now.</summary>
    Preparing = 2,

    /// <summary>The copy is on disk and plays.</summary>
    Ready = 3,

    /// <summary>It could not be made; <see cref="PreparedCopy.Failure"/> says why. A new request asks again.</summary>
    Failed = 4,

    /// <summary>Its files were removed: its source left the library, or the space was needed. A new request asks again.</summary>
    Removed = 5,
}

/// <summary>
/// A copy of one library file, converted ahead of time into something every browser plays as it is
/// (H.264 video, AAC audio, an MP4 file, SDR, no taller than the CPU ceiling), for a source this server
/// cannot convert as fast as it plays — 4K HDR on the CPU being the case it exists for. It is asked for
/// when a stream of that file is ended for falling behind, made in the background at the lowest CPU
/// priority, and from then on a viewer gets it at once instead of a conversion.
/// <para>
/// One row per (version, audio track): the audio is part of the file, and a browser plays only one
/// track of an MP4. A row is state, not history; asking again for a copy that failed or was removed
/// reuses it. Only numbers, our own sentences and what FFmpeg last wrote are stored — the last of those
/// can quote the media path, so it stays on this row and is never logged.
/// </para>
/// </summary>
public sealed class PreparedCopy
{
    /// <summary>The audio key of a file with no audio track: the row's key cannot hold a null.</summary>
    public const int NoAudio = -1;

    internal const int ReasonMaxLength = 300;
    internal const int FailureMaxLength = 300;
    internal const int DiagnosticsMaxLength = 500;

    private PreparedCopy()
    {
    }

    public Guid Id { get; private set; }

    public Guid VersionId { get; private set; }

    public Guid AssetId { get; private set; }

    /// <summary>The audio stream carried, or <see cref="NoAudio"/>. Read through <see cref="AudioStreamIndex"/>.</summary>
    public int AudioKey { get; private set; }

    public int? AudioStreamIndex => AudioKey == NoAudio ? null : AudioKey;

    public PreparedCopyState State { get; private set; }

    /// <summary>The account whose stream fell behind; who to tell when it is ready.</summary>
    public Guid RequestedBy { get; private set; }

    /// <summary>Why it was asked for, in words: the speed the stream that fell behind was converted at.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>The source's runtime, which every estimate divides by.</summary>
    public double DurationSeconds { get; private set; }

    /// <summary>How much of the video is converted and kept so far.</summary>
    public double PreparedSeconds { get; private set; }

    /// <summary>
    /// The last speed measured, as a multiple of real time: the stream's that fell behind until this copy's
    /// own conversion has been measured. Null when nothing was measured yet.
    /// </summary>
    public double? Speed { get; private set; }

    /// <summary>The source's size when its conversion started; a different size means a different file.</summary>
    public long? SourceSize { get; private set; }

    /// <summary>The plan the copy was converted with (jsonb), so the copy explains itself like a session does.</summary>
    public string? PlanJson { get; private set; }

    /// <summary>Passes that started; bounds the retries of a copy that keeps failing.</summary>
    public int Attempts { get; private set; }

    /// <summary>When the running worker took the row; null while it waits.</summary>
    public DateTimeOffset? ClaimedAt { get; private set; }

    /// <summary>The FFmpeg running for it, so a later run can stop exactly that process after a crash.</summary>
    public int? ProcessId { get; private set; }

    public DateTimeOffset? ProcessStartedAt { get; private set; }

    public string? Failure { get; private set; }

    /// <summary>The end of what FFmpeg wrote when a pass failed. Can quote the media path: this row only.</summary>
    public string? Diagnostics { get; private set; }

    public long? SizeBytes { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>When a viewer last started it; the copy played longest ago is the first to make room.</summary>
    public DateTimeOffset? LastPlayedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency counter.</summary>
    public int Version { get; private set; }

    /// <summary>Whether it is waiting for, or under, a conversion.</summary>
    public bool IsInProgress => State is PreparedCopyState.Queued or PreparedCopyState.Preparing;

    public static PreparedCopy Request(
        Guid versionId,
        Guid assetId,
        int? audioStreamIndex,
        Guid requestedBy,
        string reason,
        double durationSeconds,
        double? measuredSpeed,
        DateTimeOffset now)
    {
        if (durationSeconds <= 0 || !double.IsFinite(durationSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "A copy needs the source's runtime.");
        }

        return new PreparedCopy
        {
            Id = Uuid7.New(),
            VersionId = versionId,
            AssetId = assetId,
            AudioKey = audioStreamIndex ?? NoAudio,
            State = PreparedCopyState.Queued,
            RequestedBy = requestedBy,
            Reason = Text.Truncate(reason, ReasonMaxLength)!,
            DurationSeconds = durationSeconds,
            Speed = PositiveOrNull(measuredSpeed),
            RequestedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// Asks again for a copy that failed or was removed: it goes back in the queue from nothing, with a
    /// fresh retry budget. A copy that is queued, being made or ready is left alone.
    /// </summary>
    /// <returns>True when it was queued again.</returns>
    public bool RequestAgain(Guid requestedBy, string reason, double durationSeconds, double? measuredSpeed, DateTimeOffset now)
    {
        if (State is not (PreparedCopyState.Failed or PreparedCopyState.Removed))
        {
            return false;
        }

        State = PreparedCopyState.Queued;
        RequestedBy = requestedBy;
        Reason = Text.Truncate(reason, ReasonMaxLength)!;
        DurationSeconds = durationSeconds > 0 && double.IsFinite(durationSeconds) ? durationSeconds : DurationSeconds;
        PreparedSeconds = 0;
        Speed = PositiveOrNull(measuredSpeed);
        SourceSize = null;
        PlanJson = null;
        Attempts = 0;
        Failure = null;
        Diagnostics = null;
        SizeBytes = null;
        CompletedAt = null;
        RequestedAt = now;
        ClearProcess();
        Touch(now);
        return true;
    }

    /// <summary>
    /// A pass starts converting: the plan it converts with and the source it read. A source whose size
    /// changed since an earlier pass is a different file, so what that pass converted is dropped.
    /// </summary>
    /// <returns>True when earlier progress had to be dropped.</returns>
    public bool Start(long sourceSize, string planJson, DateTimeOffset now)
    {
        Require(PreparedCopyState.Preparing, nameof(Start));
        var stale = SourceSize is { } known && known != sourceSize;
        if (stale)
        {
            PreparedSeconds = 0;
        }

        SourceSize = sourceSize;
        PlanJson = planJson;
        Touch(now);
        return stale;
    }

    /// <summary>The FFmpeg that is converting it now, so a later run can stop it if this one dies.</summary>
    public void AttachProcess(int? processId, DateTimeOffset? startedAt, DateTimeOffset now)
    {
        Require(PreparedCopyState.Preparing, nameof(AttachProcess));
        ProcessId = processId;
        ProcessStartedAt = processId is null ? null : startedAt;
        Touch(now);
    }

    /// <summary>How far the conversion has got, and how fast it went over the last measurement.</summary>
    public void RecordProgress(double preparedSeconds, double? speed, DateTimeOffset now)
    {
        Require(PreparedCopyState.Preparing, nameof(RecordProgress));
        PreparedSeconds = Math.Clamp(preparedSeconds, 0, DurationSeconds);
        Speed = PositiveOrNull(speed) ?? Speed;
        Touch(now);
    }

    /// <summary>
    /// Preparing → Queued with what it converted kept: the host is stopping, or the system stopped FFmpeg
    /// for memory. The next pass carries on from the last finished piece.
    /// </summary>
    /// <param name="refund">Whether the pass should not count against the retries, because it moved forward.</param>
    public void Release(bool refund, DateTimeOffset now)
    {
        Require(PreparedCopyState.Preparing, nameof(Release));
        State = PreparedCopyState.Queued;
        if (refund && Attempts > 0)
        {
            Attempts -= 1;
        }

        ClaimedAt = null;
        ClearProcess();
        Touch(now);
    }

    /// <summary>Preparing → Ready: the file is in place.</summary>
    public void Complete(long sizeBytes, DateTimeOffset now)
    {
        Require(PreparedCopyState.Preparing, nameof(Complete));
        State = PreparedCopyState.Ready;
        PreparedSeconds = DurationSeconds;
        SizeBytes = Math.Max(0, sizeBytes);
        CompletedAt = now;
        ClaimedAt = null;
        Failure = null;
        Diagnostics = null;
        ClearProcess();
        Touch(now);
    }

    /// <summary>Preparing or Queued → Failed, with why; what was converted is no longer worth keeping.</summary>
    public void Fail(string failure, string? diagnostics, DateTimeOffset now)
    {
        if (State is not (PreparedCopyState.Preparing or PreparedCopyState.Queued))
        {
            throw new InvalidOperationException($"Cannot fail prepared copy {Id}: it is {State}.");
        }

        State = PreparedCopyState.Failed;
        Failure = Text.Truncate(failure, FailureMaxLength);
        Diagnostics = diagnostics is null ? null : Text.Tail(diagnostics, DiagnosticsMaxLength);
        PreparedSeconds = 0;
        ClaimedAt = null;
        ClearProcess();
        Touch(now);
    }

    /// <summary>Any state → Removed, with why. Its files are removed after this is saved, never before.</summary>
    /// <returns>False when it was already removed.</returns>
    public bool Remove(string reason, DateTimeOffset now)
    {
        if (State == PreparedCopyState.Removed)
        {
            return false;
        }

        State = PreparedCopyState.Removed;
        Failure = Text.Truncate(reason, FailureMaxLength);
        PreparedSeconds = 0;
        SizeBytes = null;
        ClaimedAt = null;
        ClearProcess();
        Touch(now);
        return true;
    }

    /// <summary>A viewer started it: it is the last to be removed when room is needed.</summary>
    public void MarkPlayed(DateTimeOffset now)
    {
        Require(PreparedCopyState.Ready, nameof(MarkPlayed));
        LastPlayedAt = now;
        Touch(now);
    }

    private void Require(PreparedCopyState expected, string operation)
    {
        if (State != expected)
        {
            throw new InvalidOperationException($"Cannot {operation} prepared copy {Id}: it is {State}, expected {expected}.");
        }
    }

    private void ClearProcess()
    {
        ProcessId = null;
        ProcessStartedAt = null;
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version += 1;
    }

    private static double? PositiveOrNull(double? value) => value is > 0 and var v && double.IsFinite(v) ? v : null;
}
