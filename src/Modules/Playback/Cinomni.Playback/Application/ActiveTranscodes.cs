using Cinomni.Playback.Diagnostics;
using Cinomni.Playback.Encoding;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>Whether a session may start a transcode, and if not, whose limit it hit.</summary>
public enum TranscodeAdmission
{
    Admitted = 1,

    /// <summary>The node is already running <see cref="PlaybackOptions.MaxConcurrentTranscodes"/>.</summary>
    NodeFull = 2,

    /// <summary>The account already holds <see cref="PlaybackOptions.MaxTranscodesPerAccount"/>.</summary>
    AccountFull = 3,
}

/// <summary>One of an account's streams, and how long nothing has been heard from its player.</summary>
public sealed record HeldSlot(Guid SessionId, TimeSpan Silent);

/// <summary>How a transcode process ended on its own: its exit code and the end of its stderr.</summary>
public sealed record TranscodeExit(Guid SessionId, int ExitCode, string Diagnostics);

/// <summary>
/// The transcodes running on this node — one per session, from the moment a slot is admitted until
/// the session ends, goes silent, or the host stops. It is the one place that holds the FFmpeg
/// processes, so it is also the one place that can stop them.
/// <para>
/// An entry is a <b>stream</b>, not only a process: it keeps its slot after FFmpeg finishes the file,
/// because the converted copy stays on disk while the viewer is still watching it. That makes
/// <see cref="PlaybackOptions.MaxConcurrentTranscodes"/> a bound on CPU and on disk at once.
/// </para>
/// <para>
/// In memory on purpose: a process does not survive the process that started it, and the sweep
/// recovers whatever a previous run left on disk (<see cref="TranscodeSweep"/>). Admission happens
/// under one lock, so two requests racing for the last slot cannot both get it.
/// </para>
/// </summary>
public sealed class ActiveTranscodes(
    PlaybackOptions options,
    TranscodeWorkspace workspace,
    TimeProvider clock,
    ILogger<ActiveTranscodes> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>Set once the host starts stopping: from then on nothing new is admitted or attached.</summary>
    private bool _stopping;

    /// <summary>
    /// Sessions being closed right now: their entry is gone, their row not yet saved. The sweep leaves
    /// them to the close in hand, which knows why the session is ending — reconciling them instead would
    /// record them as recovered.
    /// </summary>
    private readonly HashSet<Guid> _closing = [];

    /// <summary>
    /// When this registry came up — in practice, when the host started. A session started before this
    /// instant cannot have a process here, which is how the sweep tells a previous run's leftovers
    /// from this run's.
    /// </summary>
    public DateTimeOffset StartedAt { get; } = clock.GetUtcNow();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Claims a slot for <paramref name="sessionId"/> before any process exists, so the check and the
    /// claim are one step. A refused session holds nothing.
    /// </summary>
    public TranscodeAdmission TryAdmit(Guid sessionId, Guid userId)
    {
        lock (_gate)
        {
            // A host on its way down is full: a process started now would outlive the StopAllAsync that
            // already ran.
            if (_stopping || _entries.Count >= options.MaxConcurrentTranscodes)
            {
                return TranscodeAdmission.NodeFull;
            }

            if (_entries.Values.Count(entry => entry.UserId == userId) >= options.MaxTranscodesPerAccount)
            {
                return TranscodeAdmission.AccountFull;
            }

            var now = clock.GetUtcNow();
            _entries[sessionId] = new Entry(userId, now, now);
            return TranscodeAdmission.Admitted;
        }
    }

    /// <summary>
    /// Hands the admitted session its running process. False when the slot is already gone — ended
    /// while FFmpeg was starting — and then the caller still owns the process and must stop it.
    /// <paramref name="reencodes"/> is false for a remux, which copies the video into new segments
    /// without decoding it (see <see cref="Reencoding"/>).
    /// </summary>
    public bool Attach(Guid sessionId, IRunningTranscode process, bool reencodes = true)
    {
        lock (_gate)
        {
            if (_stopping || !_entries.TryGetValue(sessionId, out var entry) || entry.Process is not null)
            {
                return false;
            }

            entry.Process = process;
            entry.LastSeen = clock.GetUtcNow();
            entry.Speed = new EncodeSpeed(entry.LastSeen);
            entry.Reencodes = reencodes;
            return true;
        }
    }

    /// <summary>
    /// Takes back a stream a previous run left complete on disk: no process — FFmpeg had already
    /// finished — but a viewer may still be reading it, so it holds a slot, goes idle and reaches its
    /// lifetime (counted from <paramref name="startedAt"/>, when it was first admitted) like any other.
    /// </summary>
    public void Adopt(Guid sessionId, Guid userId, DateTimeOffset startedAt)
    {
        lock (_gate)
        {
            if (_entries.TryAdd(sessionId, new Entry(userId, startedAt, clock.GetUtcNow()) { ExitRecorded = true }))
            {
                PlaybackMetrics.RecordAdopted(sessionId);
            }
        }
    }

    /// <summary>Whether the session has a stream here, or is being closed by somebody right now.</summary>
    public bool IsTracked(Guid sessionId)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(sessionId) || _closing.Contains(sessionId);
        }
    }

    /// <summary>
    /// Ends a session's transcode on behalf of a close, holding the session back from the sweep until
    /// <paramref name="record"/> — which saves why it ended — has run.
    /// </summary>
    public async Task EndForCloseAsync(Guid sessionId, Func<Task> record)
    {
        lock (_gate)
        {
            _closing.Add(sessionId);
        }

        try
        {
            await EndAsync(sessionId);
            await record();
        }
        finally
        {
            lock (_gate)
            {
                _closing.Remove(sessionId);
            }
        }
    }

    /// <summary>
    /// Someone is still watching: a progress report or a segment request for this session.
    /// <paramref name="onScreen"/> is what a report says about its page; a request that says nothing about it
    /// leaves what was last said.
    /// </summary>
    public void Touch(Guid sessionId, bool? onScreen = null)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(sessionId, out var entry))
            {
                entry.LastSeen = clock.GetUtcNow();
                entry.OnScreen = onScreen ?? entry.OnScreen;
            }
        }
    }

    /// <summary>The account's streams, each with a slot of its own, the one started last first.</summary>
    public IReadOnlyList<HeldSlot> HeldBy(Guid userId)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            return [.. _entries
                .Where(pair => pair.Value.UserId == userId)
                .OrderByDescending(pair => pair.Value.AdmittedAt)
                .Select(pair => new HeldSlot(pair.Key, now - pair.Value.LastSeen))];
        }
    }

    /// <summary>
    /// Ends a session's transcode: frees its slot, stops its process and reclaims its output
    /// directory. Idempotent, safe for a session that never transcoded, and never throws — it runs on
    /// every way a session can end, and the request that triggered it may already be gone, which is
    /// why it takes no cancellation token.
    /// </summary>
    public async Task EndAsync(Guid sessionId)
    {
        Entry? entry;
        lock (_gate)
        {
            _entries.Remove(sessionId, out entry);
        }

        await StopAndReclaimAsync(sessionId, entry);
    }

    /// <summary>
    /// The sessions nothing has asked for in longer than a living player goes without asking: a page on the
    /// screen reports every ten seconds, and any other may be suspended by its browser, which is what
    /// <see cref="PlaybackOptions.TranscodeIdleTimeout"/> is for.
    /// </summary>
    public IReadOnlyList<Guid> Idle()
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            return [.. _entries.Where(pair => IsIdle(pair.Value, now)).Select(pair => pair.Key)];
        }
    }

    /// <summary>
    /// Ends the stream that has been silent longest among those whose player was on the screen and has said
    /// nothing for <see cref="PlaybackOptions.OnScreenSilence"/>, chosen and taken out under one lock. For a slot
    /// somebody is waiting for; <paramref name="record"/> saves why it ended, and the sweep keeps out until then.
    /// </summary>
    /// <param name="userId">Whose streams to look among, or null for everybody's.</param>
    /// <returns>The session ended, or null when no player has died.</returns>
    public async Task<Guid?> EndSilentAsync(Guid? userId, Func<Guid, Task> record)
    {
        var cutoff = clock.GetUtcNow() - PlaybackOptions.OnScreenSilence;
        Guid sessionId;
        Entry entry;
        lock (_gate)
        {
            var silent = _entries
                .Where(pair => pair.Value.OnScreen && pair.Value.LastSeen < cutoff && (userId is null || pair.Value.UserId == userId))
                .OrderBy(pair => pair.Value.LastSeen)
                .Take(1)
                .ToList();
            if (silent.Count == 0)
            {
                return null;
            }

            (sessionId, entry) = silent[0];
            _entries.Remove(sessionId);
            _closing.Add(sessionId);
        }

        try
        {
            await StopAndReclaimAsync(sessionId, entry);
            await record(sessionId);
            return sessionId;
        }
        finally
        {
            lock (_gate)
            {
                _closing.Remove(sessionId);
            }
        }
    }

    /// <summary>The streams that have held their slot for <see cref="PlaybackOptions.MaxTranscodeLifetime"/>.</summary>
    public IReadOnlyList<Guid> Expired()
    {
        var cutoff = clock.GetUtcNow() - options.MaxTranscodeLifetime;
        lock (_gate)
        {
            return [.. _entries.Where(pair => pair.Value.AdmittedAt < cutoff).Select(pair => pair.Key)];
        }
    }

    /// <summary>
    /// Ends a transcode only if it is <b>still</b> idle, deciding under the same lock that takes it
    /// out: a list from <see cref="Idle"/> is already stale by the time anyone acts on it, and a viewer
    /// who came back in between must keep their stream.
    /// </summary>
    /// <returns><c>true</c> when it was idle and has been ended.</returns>
    public async Task<bool> EndIfIdleAsync(Guid sessionId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(sessionId, out entry) || !IsIdle(entry, clock.GetUtcNow()))
            {
                return false;
            }

            _entries.Remove(sessionId);
        }

        await StopAndReclaimAsync(sessionId, entry);
        return true;
    }

    /// <summary>
    /// The sessions whose FFmpeg is still converting: attached and not exited. A stream adopted after a
    /// restart, or one whose encoder has finished the file, has nothing left to fall behind on.
    /// </summary>
    public IReadOnlyList<Guid> Converting()
    {
        lock (_gate)
        {
            return [.. _entries
                .Where(pair => pair.Value is { Speed: not null, ExitRecorded: false, Process.HasExited: false })
                .Select(pair => pair.Key)];
        }
    }

    /// <summary>
    /// The sessions of <see cref="Converting"/> whose FFmpeg decodes and encodes the video: a real load on
    /// the CPU or GPU. A remux only copies the video into new segments, which costs next to nothing.
    /// </summary>
    public IReadOnlyList<Guid> Reencoding()
    {
        lock (_gate)
        {
            return [.. _entries
                .Where(pair => pair.Value is { Speed: not null, ExitRecorded: false, Reencodes: true, Process.HasExited: false })
                .Select(pair => pair.Key)];
        }
    }

    /// <summary>
    /// Feeds a reading of how much video a session's playlist lists, and returns the speed over the
    /// window that just closed: null while warming up, between windows, or once the session is no
    /// longer converting here.
    /// </summary>
    public double? RecordEncoded(Guid sessionId, double encodedSeconds)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(sessionId, out var entry) && entry.Speed is { } speed
                ? speed.Observe(clock.GetUtcNow(), encodedSeconds)
                : null;
        }
    }

    /// <summary>
    /// Processes that have ended on their own and whose outcome has not been recorded yet. Reading
    /// them changes nothing; <see cref="ExitRecorded"/> does, once the outcome is safely persisted.
    /// </summary>
    public IReadOnlyList<TranscodeExit> PendingExits()
    {
        lock (_gate)
        {
            var exits = new List<TranscodeExit>();
            foreach (var (sessionId, entry) in _entries)
            {
                if (!entry.ExitRecorded && entry.Process is { HasExited: true, ExitCode: { } code } process)
                {
                    exits.Add(new TranscodeExit(sessionId, code, process.Diagnostics));
                }
            }

            return exits;
        }
    }

    public void ExitRecorded(Guid sessionId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(sessionId, out var entry))
            {
                entry.ExitRecorded = true;
            }
        }
    }

    /// <summary>
    /// Stops every process on the way down. Output directories stay: the sessions are still open in
    /// the database, and the next run's sweep decides whether each is adopted or reclaimed. Safe to
    /// repeat — a request that slipped in while the host was stopping is stopped by the next call.
    /// </summary>
    public async Task StopAllAsync()
    {
        List<(Guid SessionId, IRunningTranscode Process)> processes;
        lock (_gate)
        {
            _stopping = true;
            processes = [.. _entries
                .Where(pair => pair.Value.Process is not null)
                .Select(pair => (pair.Key, pair.Value.Process!))];
            _entries.Clear();
        }

        // One at a time and each on its own: a process that cannot be stopped must not leave the rest running.
        foreach (var (sessionId, process) in processes)
        {
            PlaybackMetrics.RecordStopped(sessionId);
            await StopQuietlyAsync(sessionId, process);
        }

        if (processes.Count > 0)
        {
            logger.LogInformation("Stopped {Count} transcodes on shutdown.", processes.Count);
        }
    }

    /// <summary>
    /// A player last seen on the screen needs only the floor under the idle timeout: it is never slowed down, and
    /// that is twelve reports missed. Nobody is waiting for the slot here, so a short network cut is ridden out.
    /// </summary>
    private bool IsIdle(Entry entry, DateTimeOffset now) =>
        now - entry.LastSeen > (entry.OnScreen ? PlaybackOptions.MinimumTranscodeIdleTimeout : options.TranscodeIdleTimeout);

    private async Task StopAndReclaimAsync(Guid sessionId, Entry? entry)
    {
        // The gauge follows the registry: a stream stops counting when it leaves it, not when its
        // session row happens to reach a terminal state.
        PlaybackMetrics.RecordStopped(sessionId);
        if (entry?.Process is { } process)
        {
            await StopQuietlyAsync(sessionId, process);
        }

        // After the process, never before: FFmpeg would recreate what was removed on its next segment.
        workspace.Remove(sessionId);
    }

    /// <summary>
    /// Stopping is best-effort by nature — the slot is already free by the time it runs — so a process
    /// that refuses to go is logged and left to the operating system rather than thrown at a caller who
    /// can do nothing more about it.
    /// </summary>
    private async Task StopQuietlyAsync(Guid sessionId, IRunningTranscode process)
    {
        try
        {
            await process.DisposeAsync();
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Could not stop the transcode of session {SessionId}.", sessionId);
        }
    }

    private sealed class Entry(Guid userId, DateTimeOffset admittedAt, DateTimeOffset lastSeen)
    {
        public Guid UserId { get; } = userId;

        public DateTimeOffset AdmittedAt { get; } = admittedAt;

        public DateTimeOffset LastSeen { get; set; } = lastSeen;

        /// <summary>
        /// Whether the player's last report said its page is on the screen. False until one does: a stream
        /// adopted after a restart, or a client that does not say, gets the whole idle timeout.
        /// </summary>
        public bool OnScreen { get; set; }

        public IRunningTranscode? Process { get; set; }

        public bool ExitRecorded { get; set; }

        /// <summary>Set when a process is attached; an adopted stream has none, because nothing is converting.</summary>
        public EncodeSpeed? Speed { get; set; }

        /// <summary>Whether the attached process decodes and encodes the video, rather than copying it into new segments.</summary>
        public bool Reencodes { get; set; }
    }
}
