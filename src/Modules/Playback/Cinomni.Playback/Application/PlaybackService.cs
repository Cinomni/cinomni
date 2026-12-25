using System.Data.Common;
using System.Diagnostics;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Diagnostics;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Cinomni.Kernel.Storage;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Settings;
using Cinomni.Operations.Transactions;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Diagnostics;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Cinomni.Playback.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Drives the playback lifecycle. Requesting playback queries Library for the asset (never touching
/// its tables), asks the planner to decide the delivery method (explainable), starts an FFmpeg HLS
/// transcode out-of-process when needed, and persists the session with its plan and its
/// <c>PlaybackStarted</c> event in one unit of work. Progress reports advance the session and
/// upsert the per-(user,asset) resume position.
/// <para>
/// A transcode needs a slot on the node first (<see cref="ActiveTranscodes"/>); a request past the
/// node's or the account's limit is refused with the reason, and nothing is started. From the moment a
/// slot is admitted every way out of the request either hands the process to the registry or stops it,
/// so no FFmpeg is ever left running that nothing can stop.
/// </para>
/// </summary>
public sealed partial class PlaybackService(
    PlaybackDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    ILibraryQuery library,
    IContentAccess access,
    IPlaybackPlanner planner,
    IMediaEncoder encoder,
    ActiveTranscodes transcodes,
    SessionCloser closer,
    StreamSlots slots,
    PlaybackOptions options,
    PlaybackSourceReader sources,
    StreamStarts starts,
    IMediaFiles files,
    PreparedCopies copies,
    HardwareCapabilitiesCache hardware,
    ILiveOptions<TranscodingOptions> transcoding,
    IStorageGuard guard,
    ILogger<PlaybackService> logger) : IPlaybackSessionCommands
{
    public async Task<Result<PlaybackTicket>> RequestPlaybackAsync(
        Viewer viewer,
        Guid assetId,
        ClientCapability capability,
        PlaybackPreferences? preferences = null,
        CancellationToken cancellationToken = default,
        PlaybackContinuation? continues = null)
    {
        var userId = viewer.UserId;

        var asset = await library.GetAsync(new MediaAssetId(assetId), cancellationToken);

        // A work this account may not see reads exactly like an asset that does not exist: same error,
        // same shape, no oracle. Access is checked here and again on every file the streamer serves.
        // Only an active asset plays. One that was upgraded away names a version that is history — its
        // replacement usually lands on the very same path, so planning from the old streams would serve
        // the new file under the old file's description. One whose file has gone from the disk is still in
        // the library, so a viewer who may see it is told that instead.
        if (asset is null
            || asset.Asset.State is not (MediaAssetState.Active or MediaAssetState.Missing)
            || asset.Versions.Count == 0
            || !await access.CanSeeWorkAsync(viewer, asset.Asset.WorkId, cancellationToken))
        {
            return Result<PlaybackTicket>.Failure(new Error(PlaybackErrors.AssetNotFound, "No playable asset was found."));
        }

        if (continues is not null && !await LeaveAsync(userId, continues, cancellationToken))
        {
            return Result<PlaybackTicket>.Failure(new Error(
                PlaybackErrors.StreamEnded,
                "You ended this stream from another device or tab. Press Retry to watch here again, from where you were."));
        }

        var version = PrimaryVersion(asset);

        // Before anything is opened: no session row, no FFmpeg for a file that is not there. A viewer is told
        // it is the server's file that is missing; an administrator is told where to look.
        if (asset.Asset.State == MediaAssetState.Missing || !files.Exists(version.FullPath))
        {
            return Result<PlaybackTicket>.Failure(new Error(PlaybackErrors.SourceMissing, SourceMissingMessage(viewer)));
        }

        var progress = await dbContext.Progress
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId && p.AssetId == assetId, cancellationToken);
        var workId = asset.Asset.WorkId;
        var isSeries = IsSeriesFile(asset);
        var defaults = await ReadDefaultsAsync(userId, isSeries ? workId : null, cancellationToken);

        var quality = QualityLadder.Find(preferences?.Quality, out var knownQuality);
        if (!knownQuality
            || !PlaybackTracks.TrySelectAudio(
                version, preferences?.AudioStreamIndex, progress?.AudioStreamIndex, out var audioIndex, defaults)
            || !PlaybackTracks.TrySelectSubtitle(
                version, preferences, progress?.SubtitleStreamIndex, out var subtitleIndex,
                progress?.SubtitleChoiceMade == true, defaults, audioIndex))
        {
            return Result<PlaybackTicket>.Failure(
                new Error(PlaybackErrors.InvalidPreference, "That track or quality is not available for this title."));
        }

        // A picture subtitle is burned in only when the viewer asked for it by name: one the file flags as
        // its default must not turn every play of that file into a conversion.
        var imageSubtitle = preferences?.SubtitleStreamIndex is { } chosen
            && version.Streams.FirstOrDefault(s => s.StreamIndex == chosen) is { Type: MediaStreamType.Subtitle } chosenStream
            && !PlaybackTracks.CanDisplay(chosenStream)
                ? chosen
                : (int?)null;
        var now = DateTimeOffset.UtcNow;
        var video = VideoOf(version);
        // Read before planning: a conversion crops black bars the file carries out of the stream itself.
        var pictureArea = await ReadPictureAreaAsync(version.Id.Value, cancellationToken);
        var source = await sources.ReadAsync(
            version, audioIndex, imageSubtitle, PictureAreaRules.Usable(pictureArea.Row, video?.Width, video?.Height),
            cancellationToken);
        var plan = planner.Plan(source, capability, quality);

        // A file this server cannot convert as fast as it plays may have a copy made for it ahead of time.
        // Ready, it is played as it is instead of converting; still being made, the viewer is told when.
        PreparedCopy? copy = null;
        if (plan.Method == PlaybackMethod.Transcode && plan.BurnInSubtitleIndex is null && PreparedCopyPlans.Plays(capability))
        {
            copy = await copies.ReadyAsync(version.Id.Value, audioIndex, version.Size, cancellationToken);
            if (copy is not null)
            {
                plan = PreparedCopyPlans.ForSession(
                    plan, copy.CompletedAt ?? DateTimeOffset.UtcNow, copy.Reason, viewerChoseQuality: quality is not null,
                    streamCrop: copy.PlanJson is { } converted ? PlaybackPlan.FromJson(converted).StreamCrop : null);
            }
            else if (plan.Backend == EncoderBackend.Software
                && copies.Enabled
                && await copies.ProgressAsync(version.Id.Value, audioIndex, cancellationToken) is { } preparing)
            {
                return Result<PlaybackTicket>.Failure(
                    new Error(PlaybackErrors.Preparing, PlaybackFailureExplainer.Preparing(plan, preparing)));
            }
        }
        var durationTicks = DurationTicksOf(version, progress);
        var resumePosition = preferences?.StartPositionTicks is { } start
            ? Math.Max(0, start)
            : progress is { Resumable: true } ? progress.PositionTicks : 0;
        if (durationTicks is { } runtime)
        {
            // A place past the end is one no stream ever reaches, and the player would wait for it.
            resumePosition = Math.Min(resumePosition, runtime - Math.Min(TimeSpan.TicksPerSecond, runtime / 100));
        }

        var streamStart = await starts.FindAsync(
            plan.Method, version.FullPath, NoLaterThanTheLastPart(resumePosition, durationTicks), cancellationToken);

        var session = PlaybackSession.Create(
            userId, assetId, asset.Asset.WorkId, version.Id.Value, version.FullPath, ContainerOf(version.FullPath),
            plan, audioIndex, subtitleIndex, resumePosition, playSessionId: null, now, durationTicks ?? 0, copy?.Id);
        session.Begin(now);

        var events = new List<IDomainEvent> { new PlaybackStarted(session.Id, userId, assetId, plan.Method.ToString()) };
        var canBurnIn = transcoding.Current.BurnInImageSubtitles && hardware.Current.SubtitleOverlay;
        // A row that could not be read costs the crop, never the film: the frame is shown whole.
        var crop = pictureArea.Read
            ? PictureAreaRules.Present(
                pictureArea.Row,
                video?.Width,
                video?.Height,
                plan.BurnInSubtitleIndex,
                croppedInStream: plan.StreamCrop is not null,
                reencodes: plan.Method == PlaybackMethod.Transcode)
            : new PictureCropView(PictureCrop.None, null);
        var media = new PlaybackMediaView(
            PlaybackTracks.Audio(version),
            PlaybackTracks.Subtitles(version, canBurnIn),
            QualityLadder.OfferedFor(video?.Width, video?.Height),
            quality?.Id ?? QualityLadder.Original,
            streamStart.Ticks,
            durationTicks,
            plan.BurnInSubtitleIndex,
            crop.Area,
            crop.Crop);
        var ticket = new PlaybackTicket(
            new PlaybackSessionId(session.Id), plan.Method, plan.ToView(),
            new StreamSelectionView(audioIndex, subtitleIndex), resumePosition, media);

        // Only a session that really started remembers what the viewer asked for: a refusal did not play it.
        Task RememberChoicesAsync() => RememberExplicitChoicesAsync(
            userId, asset, version, isSeries, preferences, audioIndex, subtitleIndex, now, cancellationToken);

        if (!PlaybackMetrics.IsEncoded(plan.Method))
        {
            await PersistAsync(session, events, cancellationToken);
            await RememberChoicesAsync();
            await WantPictureAreaAsync(pictureArea, assetId, version.Id.Value, now, cancellationToken);
            if (copy is not null)
            {
                await copies.MarkPlayedAsync(copy.Id, cancellationToken);
            }

            return Result<PlaybackTicket>.Success(ticket);
        }

        // Below the floor nothing new is converted, and a session that was never admitted leaves no row and
        // no process. Direct play returned above and streams already running are not asked.
        var room = guard.Check(StorageArea.Transcodes);
        if (!room.Allowed)
        {
            PlaybackMetrics.RecordRefused(plan.Method.ToString());
            logger.LogInformation("Refused a {Method} for session {SessionId}: {Reason}.", plan.Method, session.Id, room.Reason);
            return Result<PlaybackTicket>.Failure(new Error(PlaybackErrors.StorageLow, StorageLowMessage(room)));
        }

        var admission = await slots.AdmitAsync(session.Id, userId, cancellationToken);
        if (admission != TranscodeAdmission.Admitted)
        {
            PlaybackMetrics.RecordRefused(plan.Method.ToString());
            logger.LogInformation("Refused a {Method} for session {SessionId}: {Admission}.", plan.Method, session.Id, admission);
            return Result<PlaybackTicket>.Failure(Refusal(admission));
        }

        try
        {
            var failure = await StartTranscodeAsync(
                session, plan, source, audioIndex, subtitleIndex, streamStart, events, now, cancellationToken);
            if (failure is not null)
            {
                // The slot and any partial output go now; the failed session row is history worth keeping.
                await transcodes.EndAsync(session.Id);
            }

            await PersistAsync(session, events, cancellationToken);
            if (failure is { } error)
            {
                return Result<PlaybackTicket>.Failure(error);
            }

            await RememberChoicesAsync();
            await WantPictureAreaAsync(pictureArea, assetId, version.Id.Value, now, cancellationToken);
            return Result<PlaybackTicket>.Success(ticket);
        }
        catch
        {
            // A cancelled request or a row that never committed: nothing else will ever name this
            // process, so it is stopped here or never.
            await transcodes.EndAsync(session.Id);
            throw;
        }
    }

    /// <summary>
    /// Ends the session a player is moving on from, before the new one asks for a slot. The player also stops it
    /// itself, but the two requests leave together and in no order: at the limit, a change of quality or a
    /// reconnection was refused because of the very stream it replaced.
    /// </summary>
    /// <returns>False when the player must not go on by itself: its viewer ended the stream from elsewhere.</returns>
    private async Task<bool> LeaveAsync(Guid userId, PlaybackContinuation continues, CancellationToken cancellationToken)
    {
        var earlier = await dbContext.Sessions
            .AsNoTracking()
            .Where(s => s.Id == continues.SessionId.Value && s.UserId == userId)
            .Select(s => new { s.Id, s.EndReason })
            .FirstOrDefaultAsync(cancellationToken);
        if (earlier is null)
        {
            return true; // unknown, or somebody else's: nothing to leave
        }

        if (continues.IsAutomatic && earlier.EndReason == PlaybackEndReason.EndedElsewhere)
        {
            return false;
        }

        await closer.CloseAsync(earlier.Id, PlaybackEndReason.Stopped, cancellationToken);
        return true;
    }

    public async Task<bool> ReportProgressAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        long positionTicks,
        long durationTicks,
        bool isPaused,
        CancellationToken cancellationToken = default,
        long? sequence = null,
        bool? isHidden = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            dbContext.ChangeTracker.Clear();
            var session = await dbContext.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId.Value, cancellationToken);
            if (session is null || session.UserId != viewer.UserId)
            {
                return true; // unknown session or not the caller's: nothing is said about it
            }

            // Access again, on every report, like every segment the streamer serves. A viewer who may no
            // longer see the title does not get to keep its stream alive — and its slot — by reporting: the
            // session is closed now instead of when it goes idle.
            if (session.WorkId is not { } workId || !await access.CanSeeWorkAsync(viewer, workId, cancellationToken))
            {
                await closer.CloseAsync(session.Id, PlaybackEndReason.AccessRevoked, cancellationToken);
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            var progress = await dbContext.Progress.FirstOrDefaultAsync(
                p => p.UserId == session.UserId && p.AssetId == session.AssetId, cancellationToken);
            var isLate = progress?.IsStale(session.Id, session.StartedAt, sequence, now) == true;

            // A report is the viewer saying they are still there, whatever it says about the position. A late one
            // is not believed when it says that the page is in sight: it may have been hidden since.
            transcodes.Touch(session.Id, onScreen: isLate && isHidden == false ? null : !isHidden);

            // A player that was away long enough to be taken for gone is told so, rather than left to play what
            // it has and find out from a segment that is not there. One whose stream failed finds out why there.
            var hasStream = !PlaybackMetrics.IsEncoded(session.Method)
                || session.State != PlaybackState.Completed
                || transcodes.IsTracked(session.Id);

            // A late or repeated report must not take the position back from a newer one — nor move the
            // session, whose own position the sweep and the failure screens read.
            if (isLate)
            {
                return hasStream;
            }

            var completed = session.ReportProgress(positionTicks, durationTicks, isPaused, now);
            if (session.State == PlaybackState.Starting)
            {
                return hasStream; // a report before Begin — nothing to persist
            }

            // Watched past the threshold completes the session, but the stream stays on the gauge until it
            // really ends: the credits are still being converted and served. The runtime recorded is the
            // session's, never the report's: see PlaybackSession.DurationTicks.
            await UpsertProgressAsync(
                session, progress, positionTicks, session.DurationTicks, completed, sequence, now, cancellationToken);

            try
            {
                await unitOfWork.ExecuteAsync(async token =>
                {
                    await dbContext.SaveChangesAsync(token);
                    await eventBus.PublishAsync(
                        new PlaybackProgressUpdated(session.Id, session.PositionTicks, isPaused, session.ProgressSeq), token);
                    if (completed)
                    {
                        await eventBus.PublishAsync(new PlaybackCompleted(session.Id, session.UserId, session.AssetId), token);
                    }
                }, cancellationToken);
                return hasStream;
            }
            catch (Exception ex) when (ex is DbUpdateException && attempt < 3)
            {
                // The session row (its version) or the progress row (a first report racing another) was saved
                // by someone else in between — the player's last report and its stop land together. Read both
                // again and judge the report against what is there now.
            }
        }
    }

    public async Task<bool> ChooseSubtitleAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        int? subtitleStreamIndex,
        CancellationToken cancellationToken = default)
    {
        var session = await dbContext.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId.Value, cancellationToken);
        if (session is null || session.UserId != viewer.UserId)
        {
            return false;
        }

        var asset = await library.GetAsync(new MediaAssetId(session.AssetId), cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id.Value == session.VersionId);
        if (subtitleStreamIndex is { } index
            && version?.Streams.Any(s => s.StreamIndex == index && s.Type == MediaStreamType.Subtitle) != true)
        {
            return false;
        }

        session.ChooseSubtitle(subtitleStreamIndex, DateTimeOffset.UtcNow);
        await unitOfWork.ExecuteAsync(token => dbContext.SaveChangesAsync(token), cancellationToken);

        // Remembered now, not at the next report: a viewer who switches and closes the tab has still chosen.
        if (asset is not null && version is not null)
        {
            await RememberExplicitChoicesAsync(
                session.UserId, asset, version, IsSeriesFile(asset),
                subtitleStreamIndex is null ? new PlaybackPreferences(SubtitlesOff: true) : new PlaybackPreferences(SubtitleStreamIndex: subtitleStreamIndex),
                audioIndex: null, subtitleIndex: subtitleStreamIndex, DateTimeOffset.UtcNow, cancellationToken);
        }

        return true;
    }

    public Task StopPlaybackAsync(Guid userId, PlaybackSessionId sessionId, CancellationToken cancellationToken = default) =>
        CloseOwnAsync(userId, sessionId, PlaybackEndReason.Stopped, cancellationToken);

    public Task EndStreamAsync(Guid userId, PlaybackSessionId sessionId, CancellationToken cancellationToken = default) =>
        CloseOwnAsync(userId, sessionId, PlaybackEndReason.EndedElsewhere, cancellationToken);

    private async Task CloseOwnAsync(
        Guid userId, PlaybackSessionId sessionId, PlaybackEndReason reason, CancellationToken cancellationToken)
    {
        var owner = await dbContext.Sessions
            .AsNoTracking()
            .Where(s => s.Id == sessionId.Value)
            .Select(s => (Guid?)s.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        if (owner != userId)
        {
            return; // unknown session or not the caller's: nothing is stopped
        }

        await closer.CloseAsync(sessionId.Value, reason, cancellationToken);
    }

    private static string StorageLowMessage(StorageVerdict verdict) => verdict.Reason is StorageReasons.Missing or StorageReasons.InLibraryFolder
        ? "The folder where converted streams are written cannot be used right now, so this video cannot be converted. "
            + "Videos that play without conversion still work. Ask the administrator to check the server's storage."
        : "The server is low on disk space, so this video cannot be converted right now. "
            + "Videos that play without conversion still work, and streams already running are not affected. "
            + "Ask the administrator to free some space.";

    private static Error Refusal(TranscodeAdmission admission) => admission == TranscodeAdmission.AccountFull
        ? new Error(
            PlaybackErrors.TranscodeLimit,
            "You already have as many streams being converted as your account allows. End one of them to start this one; "
            + "one that was left open by a closed device ends by itself within a few minutes.")
        : new Error(
            PlaybackErrors.TranscodeLimit,
            "The server is converting as many streams as it can right now. Try again when one of them ends.");

    private async Task<Error?> StartTranscodeAsync(
        PlaybackSession session,
        PlaybackPlan plan,
        PlaybackSource source,
        int? audioIndex,
        int? subtitleIndex,
        StreamStart start,
        List<IDomainEvent> events,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var copy = plan.Method == PlaybackMethod.Remux;
        var hevcOut = !copy && plan.OutputCodec == VideoOutputCodec.Hevc;
        var videoCodec = copy ? "copy" : hevcOut ? "libx265" : "libx264";
        var audioCodec = copy && !plan.AudioConverted ? "copy" : "aac";
        var job = TranscodeJob.Prepare(session.Id, videoCodec, audioCodec, hls: true, now);
        session.AddTranscodeJob(job);
        events.Add(new TranscodeStarted(job.Id, session.Id, plan.TranscodeReasons));

        var outputDirectory = Path.Combine(options.TranscodeRoot, session.Id.ToString());
        var method = plan.Method.ToString();

        // One span for the launch, so an FFmpeg that takes ten seconds to produce a manifest is visible
        // as ten seconds of somebody waiting. No path and no account: the tag is the bounded method.
        using var activity = CinomniTelemetry.Source.StartActivity("transcode.start", ActivityKind.Internal);
        activity?.SetTag(CinomniTelemetry.Tags.Module, CinomniTelemetry.Modules.Playback);
        activity?.SetTag(CinomniTelemetry.Tags.Method, method);

        try
        {
            // Out-of-process side effect, outside the transaction.
            var output = await encoder.StartHlsAsync(
                new TranscodeRequest(
                    session.FullPath, outputDirectory, videoCodec, audioCodec, plan.Backend, plan.DecodeAccelerated,
                    audioIndex, subtitleIndex, plan.TargetMaxWidth, plan.TargetMaxHeight, plan.TargetBitrateKbps,
                    start.Seconds)
                {
                    ReadFromSeconds = start.ReadFromSeconds,
                    ViewerAtSeconds = Math.Max(0, TimeSpan.FromTicks(session.PositionTicks).TotalSeconds - start.Seconds),
                    ToneMap = plan.ToneMapped,
                    DolbyVisionDevice = plan.DolbyVisionDevice,
                    BurnInSubtitleIndex = plan.BurnInSubtitleIndex,
                    SourceSize = source is { VideoWidth: > 0 and var width, VideoHeight: > 0 and var height } ? (width, height) : null,
                    AudioChannels = plan.AudioChannels,
                    // A browser plays HEVC only from fragmented MP4 — a conversion to it, or a copy of it.
                    // So it does a copy of AV1 or VP9.
                    Fmp4Segments = hevcOut || (copy && StreamFormat.NeedsFragmentedMp4(source.VideoCodec)),
                    CopiedVideo = copy ? source.VideoCodec : null,
                    Tuning = EncodeTuning.From(transcoding.Current),
                    // Never on a copy: there is no frame to crop when the video is not decoded.
                    Crop = copy ? null : plan.StreamCrop,
                },
                cancellationToken);
            if (!transcodes.Attach(session.Id, output.Process, reencodes: !copy))
            {
                // The slot was ended while FFmpeg was starting (the host is stopping, or the start took
                // longer than the idle timeout): this process has no owner but us.
                await output.Process.DisposeAsync();
                throw new InvalidOperationException("The transcode was released before it could be served.");
            }

            job.MarkRunning(
                Path.GetDirectoryName(output.ManifestPath) ?? outputDirectory,
                output.Process.ProcessId,
                output.Process.StartedAt);
            if (output.BackendUsed != plan.Backend)
            {
                // The encoder already retried once, bounded, inside StartHlsAsync — this only persists
                // the fact so a session transcoding in software despite a plan naming hardware is
                // explainable rather than a silent discrepancy.
                job.RecordFallback($"hardware backend '{plan.Backend}' failed; fell back to '{output.BackendUsed}'");
                logger.LogWarning(
                    "Session {SessionId} fell back from {Planned} to {Used} after the planned backend failed.",
                    session.Id, plan.Backend, output.BackendUsed);
            }

            PlaybackMetrics.RecordStarted(session.Id, method);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // What FFmpeg wrote to stderr can quote the media path, so it goes on the job row and nowhere
            // else: the log, the trace and the event carry the exit code. Any other failure is ours, and
            // its stack is what somebody debugging it needs.
            if (ex is TranscodeStartFailedException ffmpeg)
            {
                logger.LogWarning(
                    "Transcode failed to start for session {SessionId}: {Summary}", session.Id, ffmpeg.Message);
                job.MarkFailed(TranscodeJob.Explain(ffmpeg.Message, ffmpeg.Diagnostics));
            }
            else
            {
                logger.LogWarning(ex, "Transcode failed to start for session {SessionId}.", session.Id);
                job.MarkFailed(ex.Message);
            }

            activity?.SetStatus(ActivityStatusCode.Error);
            PlaybackMetrics.RecordFailed(method);
            session.Fail(now);
            events.Add(new TranscodeFailed(job.Id, ex.Message));
            return new Error(PlaybackErrors.TranscodeFailed, "Could not start the transcode.");
        }
    }

    private async Task PersistAsync(PlaybackSession session, IReadOnlyList<IDomainEvent> events, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.Sessions.Add(session); // new root → cascade inserts the transcode job
            await dbContext.SaveChangesAsync(token);
            foreach (var domainEvent in events)
            {
                await eventBus.PublishAsync(domainEvent, token);
            }
        }, cancellationToken);

    private async Task UpsertProgressAsync(
        PlaybackSession session,
        PlaybackProgress? progress,
        long positionTicks,
        long durationTicks,
        bool completed,
        long? sequence,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (progress is null)
        {
            progress = PlaybackProgress.Create(session.UserId, session.AssetId, now);
            dbContext.Progress.Add(progress);
        }

        await CorrelateAsync(progress, session.AssetId, cancellationToken);

        progress.Record(
            positionTicks, durationTicks, session.AudioStreamIndex, session.SubtitleStreamIndex, now,
            session.Id, session.StartedAt, sequence);
        if (completed)
        {
            progress.CountPlay(now);
        }
    }

    /// <summary>
    /// Stamps the row's catalog correlation from the asset (⇢ Library, by interface). Only the first
    /// report of a (user, asset) pair pays for the lookup — and it also back-fills rows written before
    /// the columns existed, so "continue watching" converges without a data migration.
    /// </summary>
    private async Task CorrelateAsync(PlaybackProgress progress, Guid assetId, CancellationToken cancellationToken)
    {
        if (progress is { WorkId: not null, UnitId: not null })
        {
            return;
        }

        var asset = await library.GetAsync(new MediaAssetId(assetId), cancellationToken);
        if (asset is null)
        {
            return;
        }

        // A multi-episode file serves several units and progress is per asset, so the first unit
        // is the one recorded — see PlaybackProgress.UnitId.
        progress.Correlate(asset.Asset.WorkId, asset.UnitIds?.FirstOrDefault());
    }

    /// <summary>
    /// The file's runtime: what the probe measured, else what a player last reported for it — a version
    /// registered before the runtime was recorded still gets a full timeline once it has been played.
    /// </summary>
    private static long? DurationTicksOf(MediaVersionSummary version, PlaybackProgress? progress)
    {
        if (version.DurationSeconds is > 0 and var seconds)
        {
            return TimeSpan.FromSeconds(seconds).Ticks;
        }

        return progress is { DurationTicks: > 0 } ? progress.DurationTicks : null;
    }

    /// <summary>
    /// A runtime on record can be a little longer than the file, and a stream asked to begin after its last
    /// frame has nothing in it and fails to start. So none begins in the last half minute: the player seeks
    /// the rest of the way, which takes a moment. Beginning at zero instead made it wait for the whole film.
    /// </summary>
    private static long NoLaterThanTheLastPart(long positionTicks, long? durationTicks) =>
        durationTicks is { } duration
            ? Math.Min(positionTicks, Math.Max(0, duration - TimeSpan.FromSeconds(30).Ticks))
            : positionTicks;

    private static MediaVersionSummary PrimaryVersion(MediaAssetDetail asset) =>
        asset.Versions.FirstOrDefault(v => v.Id == asset.Asset.PrimaryVersionId) ?? asset.Versions[0];

    /// <summary>
    /// What is known about black bars in the file, read once per session. Never fails the session: a
    /// database hiccup here costs the crop, not the film, and comes back as not <c>Read</c>.
    /// </summary>
    private async Task<(PictureArea? Row, bool Read)> ReadPictureAreaAsync(Guid versionId, CancellationToken cancellationToken)
    {
        try
        {
            var row = await dbContext.PictureAreas.AsNoTracking()
                .FirstOrDefaultAsync(r => r.VersionId == versionId, cancellationToken);
            return (row, true);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not read the picture area of version {VersionId}; it plays whole.", versionId);
            return (null, false);
        }
    }

    /// <summary>
    /// Puts a file not looked at yet at the front of <see cref="PictureAreaWorker"/>'s queue, once its
    /// session has actually started: a request refused for want of a slot, or one whose conversion would
    /// not start, is nobody watching. Never fails the session, which is already under way.
    /// </summary>
    private async Task WantPictureAreaAsync(
        (PictureArea? Row, bool Read) pictureArea, Guid assetId, Guid versionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!pictureArea.Read || pictureArea.Row is { State: not PictureAreaOutcome.Pending })
        {
            return;
        }

        try
        {
            await PictureAreaRequests.WantAsync(dbContext, versionId, assetId, now, cancellationToken);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not queue the picture area of version {VersionId}; it is asked for at the next start.", versionId);
        }
    }

    private static MediaStreamSummary? VideoOf(MediaVersionSummary version) => PlaybackSourceReader.VideoOf(version);

    private static string ContainerOf(string path) => PlaybackSourceReader.ContainerOf(path);
}
