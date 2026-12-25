using System.Globalization;
using Cinomni.Kernel.Storage;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Cinomni.Playback.Planning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Makes prepared copies, one at a time, oldest request first. A pass claims a copy, plans its conversion
/// from the library file as it is now, converts the picture in pieces from where the last pass stopped,
/// and — once the picture is done — joins the pieces with the sound into the finished MP4.
/// <para>
/// Nothing here is in a hurry, and none of it may hurt a viewer: FFmpeg runs at the lowest CPU priority
/// and is the first thing the system stops when memory runs out. A pass the host stops, or the system
/// stops for memory, keeps every piece it finished and goes back in the queue; only a pass that fails
/// without moving forward counts against <see cref="MaxAttempts"/>. Conversion runs outside any
/// transaction; each change to the row is a short save of its own.
/// </para>
/// </summary>
public sealed class PreparedCopyProcessor(
    PlaybackDbContext dbContext,
    ILibraryQuery library,
    PlaybackSourceReader sources,
    IPlaybackPlanner planner,
    IMediaEncoder encoder,
    IPreparedCopyAssembler assembler,
    PreparedCopyStore store,
    PreparedCopies copies,
    OrphanedTranscodeTerminator orphans,
    ILiveOptions<PreparedCopyOptions> settings,
    ILiveOptions<TranscodingOptions> transcoding,
    IStorageGuard guard,
    ILogger<PreparedCopyProcessor> logger)
{
    /// <summary>Passes that fail without moving forward before a copy is given up on.</summary>
    internal const int MaxAttempts = 5;

    /// <summary>
    /// Every pass's timestamps start this far above where it starts in the film, so the first pass never
    /// begins below zero (a stream with B-frames would) and every pass lines up with the others.
    /// </summary>
    internal const double TimestampBase = 10;

    /// <summary>How long a pass may go without finishing a piece before it is taken for stuck.</summary>
    internal static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(20);

    /// <summary>What a copy needs on top of its own size while it is joined: the pieces and the file exist together.</summary>
    private const double JoinFactor = 2;

    /// <summary>Space always left free on the volume, whatever the budget says.</summary>
    private const long FreeReserveBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>A copy played this recently may be on somebody's screen: it is never removed to make room.</summary>
    private static readonly TimeSpan InUseWindow = TimeSpan.FromHours(12);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MeasureInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gives back every claim nothing is working on, stopping the FFmpeg it recorded if that is still
    /// running. The worker is the only owner of claims and works on one copy at a time, so between passes
    /// any claim still standing was left by a run that stopped, or by a pass whose own release could not
    /// be saved (the database was down): called when the worker starts, and before every claim.
    /// </summary>
    public async Task ReleaseClaimsAsync(CancellationToken cancellationToken = default)
    {
        var claimed = await dbContext.PreparedCopies
            .Where(c => c.State == PreparedCopyState.Preparing)
            .ToListAsync(cancellationToken);
        foreach (var copy in claimed)
        {
            if (copy.ProcessId is { } processId && copy.ProcessStartedAt is { } startedAt && store.DirectoryPath(copy.Id) is { } directory
                && await orphans.TryTerminateAsync(processId, startedAt, directory) == OrphanOutcome.Survived)
            {
                logger.LogWarning("The FFmpeg left converting prepared copy {CopyId} could not be stopped; its claim stays.", copy.Id);
                continue;
            }

            copy.Release(refund: true, DateTimeOffset.UtcNow);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// Brings the copies in line with the library and the disk: a copy whose file left the library is
    /// removed, and a directory under the root that no live copy names is deleted. Returns how many
    /// copies were removed.
    /// </summary>
    public async Task<int> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        var active = (await library.ListActiveVersionPathsAsync(cancellationToken)).Select(v => v.VersionId).ToHashSet();
        var live = await dbContext.PreparedCopies.AsNoTracking()
            .Where(c => c.State != PreparedCopyState.Removed && c.State != PreparedCopyState.Failed)
            .Select(c => new { c.Id, c.VersionId, c.State })
            .ToListAsync(cancellationToken);

        var removed = 0;
        foreach (var copy in live.Where(c => !active.Contains(c.VersionId) && c.State != PreparedCopyState.Preparing))
        {
            if (await copies.RemoveAsync(copy.Id, "Its file left the library.", cancellationToken))
            {
                removed++;
            }
        }

        var named = live.Where(c => active.Contains(c.VersionId)).Select(c => c.Id).ToHashSet();
        foreach (var directory in store.Directories().Where(id => !named.Contains(id)))
        {
            if (store.HoldsOnlyCopyFiles(directory))
            {
                store.Remove(directory);
            }
            else
            {
                logger.LogWarning(
                    "Left the directory {Directory} under the prepared copy root alone: it holds something other than a copy.",
                    directory);
            }
        }

        return removed;
    }

    /// <summary>Works on the oldest queued copy. False when there was nothing to do, or copies are turned off.</summary>
    public async Task<bool> RunNextAsync(CancellationToken cancellationToken = default)
    {
        if (!settings.Current.Enabled)
        {
            return false;
        }

        await ReleaseClaimsAsync(cancellationToken);
        if (await ClaimNextAsync(cancellationToken) is not Guid copyId)
        {
            return false;
        }

        try
        {
            await PrepareAsync(copyId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseQuietlyAsync(copyId, refund: true);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A pass over prepared copy {CopyId} failed; it is retried.", copyId);
            await ReleaseQuietlyAsync(copyId, refund: false);
        }

        return true;
    }

    private async Task PrepareAsync(Guid copyId, CancellationToken cancellationToken)
    {
        var copy = await dbContext.PreparedCopies.FirstAsync(c => c.Id == copyId, cancellationToken);
        if (copy.Attempts > MaxAttempts)
        {
            await FailAsync(copy, "It failed too many times; asking to play the file again tries once more.", null, cancellationToken);
            return;
        }

        var asset = await library.GetAsync(new MediaAssetId(copy.AssetId), cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id.Value == copy.VersionId);
        if (asset?.Asset.State != MediaAssetState.Active || version is null || !File.Exists(version.FullPath))
        {
            await FailAsync(copy, "Its file is no longer in the library.", null, cancellationToken);
            return;
        }

        if (copy.AudioStreamIndex is { } audio
            && !version.Streams.Any(s => s.Type == MediaStreamType.Audio && s.StreamIndex == audio))
        {
            await FailAsync(copy, "Its audio track is no longer in the file.", null, cancellationToken);
            return;
        }

        // A file whose black bars were found is cropped in the copy itself, so every surface — the browser's
        // own picture-in-picture, a phone's own full screen — shows only the picture.
        var video = PlaybackSourceReader.VideoOf(version);
        var pictureArea = await dbContext.PictureAreas.AsNoTracking()
            .FirstOrDefaultAsync(row => row.VersionId == version.Id.Value, cancellationToken);
        var source = await sources.ReadAsync(
            version, copy.AudioStreamIndex, imageSubtitle: null,
            PictureAreaRules.Usable(pictureArea, video?.Width, video?.Height), cancellationToken);
        var tuning = transcoding.Current;
        var plan = planner.Plan(source, PreparedCopyPlans.Target(tuning.SoftwareMaxHeight));
        if (plan.Method != PlaybackMethod.Transcode)
        {
            await FailAsync(copy, "The file plays without a conversion, so it needs no copy.", null, cancellationToken);
            return;
        }

        if (copy.Start(version.Size, plan.ToJson(), DateTimeOffset.UtcNow))
        {
            store.Remove(copy.Id); // a different file now: what an earlier pass converted is of another one
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Joined and moved into place by a pass that stopped before it could say so: finish it, never redo it.
        if (store.FilePath(copy.Id) is not null)
        {
            await CompleteAsync(copy, cancellationToken);
            return;
        }

        // Below the floor nothing new is begun; a copy already under way is left to go on, as the guard
        // is only asked about writes that have not started.
        if (!guard.Check(StorageArea.Prepared, (long)EstimateBytes(copy.DurationSeconds, plan)).Allowed
            && store.BytesOf(copy.Id) == 0)
        {
            await FailAsync(copy,
                "The disk where copies are kept is below its free-space floor. Free some space and play the file again to prepare it.",
                null, cancellationToken);
            return;
        }

        if (!await EnsureRoomAsync(copy, plan, cancellationToken))
        {
            await FailAsync(copy,
                "There was not enough room for it. An administrator can raise Prepared copy space in Console → Settings → "
                + "Playback, or free disk space where the copies are kept.",
                null, cancellationToken);
            return;
        }

        // Where the picture starts after the file's own start: the pieces are timed from the first picture,
        // and a seek counts from the start of the file, so a pass that carries on seeks this much further.
        var videoStart = await assembler.VideoStartAsync(version.FullPath, cancellationToken);
        var pieces = store.Commit(copy.Id);
        if (!store.IsVideoDone(copy.Id))
        {
            var outcome = await ConvertAsync(copy, version, plan, pieces, videoStart, cancellationToken);
            if (outcome != PassOutcome.VideoDone)
            {
                return;
            }

            pieces = store.Commit(copy.Id);
            store.MarkVideoDone(copy.Id);
        }

        await JoinAsync(copy, version, plan, pieces, videoStart, cancellationToken);
    }

    private enum PassOutcome
    {
        VideoDone = 1,
        Stopped = 2,
    }

    /// <summary>One pass of FFmpeg over the picture, from the end of the kept pieces to the end of the film or until it stops.</summary>
    private async Task<PassOutcome> ConvertAsync(
        PreparedCopy copy,
        MediaVersionSummary version,
        PlaybackPlan plan,
        IReadOnlyList<PreparedPiece> pieces,
        double videoStart,
        CancellationToken cancellationToken)
    {
        // How much picture is kept, and where the next piece begins in the file's own time. The first pass
        // does not seek: its frames carry their own place, the picture's start included.
        var start = Math.Round(pieces.Sum(p => p.Seconds), 3);
        var seek = start > 0 ? Math.Round(start + videoStart, 3) : 0;
        if (store.PreparePass(copy.Id) is not { } passDirectory)
        {
            await FailAsync(copy, "The folder for prepared copies is not usable.", null, cancellationToken);
            return PassOutcome.Stopped;
        }

        var request = new TranscodeRequest(
            version.FullPath, passDirectory, "libx264", "aac", plan.Backend, plan.DecodeAccelerated,
            AudioStreamIndex: null, SubtitleStreamIndex: null,
            plan.TargetMaxWidth, plan.TargetMaxHeight, plan.TargetBitrateKbps, seek)
        {
            ToneMap = plan.ToneMapped,
            DolbyVisionDevice = plan.DolbyVisionDevice,
            Crop = plan.StreamCrop,
            VideoOnly = true,
            SegmentStartNumber = NextPieceNumber(pieces),
            TimestampOffsetSeconds = TimestampBase + seek,
            Background = true,
            Tuning = EncodeTuning.From(transcoding.Current),
        };

        TranscodeOutput output;
        try
        {
            output = await encoder.StartHlsAsync(request, cancellationToken);
        }
        catch (TranscodeStartFailedException failed)
        {
            await StopPassAsync(copy, start, progressed: false, $"FFmpeg could not start it ({failed.Message})", failed.Diagnostics, cancellationToken);
            return PassOutcome.Stopped;
        }

        await using var process = output.Process;
        copy.AttachProcess(process.ProcessId, process.StartedAt, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Preparing copy {CopyId} from {Start:0} s of {Duration:0} s on {Backend}.", copy.Id, start, copy.DurationSeconds, output.BackendUsed);

        var watch = await WatchAsync(copy, process, start, cancellationToken);
        if (watch != WatchOutcome.Exited)
        {
            await process.DisposeAsync();
        }

        var kept = store.Commit(copy.Id);
        var reached = kept.Sum(p => p.Seconds);
        var progressed = reached > start + 0.001;
        if (watch == WatchOutcome.Exited && process.ExitCode == 0)
        {
            copy.RecordProgress(reached, copy.Speed, DateTimeOffset.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);
            return PassOutcome.VideoDone;
        }

        if (watch == WatchOutcome.TurnedOff)
        {
            // The operator's choice, not the copy's fault: it waits, with what it kept, until copies are on again.
            copy.RecordProgress(reached, null, DateTimeOffset.UtcNow);
            copy.Release(refund: true, DateTimeOffset.UtcNow);
            await dbContext.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Stopped preparing copy {CopyId} at {Reached:0} s: prepared copies were turned off.", copy.Id, reached);
            return PassOutcome.Stopped;
        }

        var why = watch == WatchOutcome.Stalled
            ? "FFmpeg stopped making progress"
            : process.ExitCode is { } exit && TranscodeJob.WasKilled(exit)
                ? "the system stopped FFmpeg, almost always for lack of memory"
                : string.Create(CultureInfo.InvariantCulture, $"FFmpeg exited with code {process.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}");
        await StopPassAsync(copy, reached, progressed, why, process.Diagnostics, cancellationToken);
        return PassOutcome.Stopped;
    }

    private enum WatchOutcome
    {
        /// <summary>FFmpeg exited on its own; its exit code says how.</summary>
        Exited = 1,

        /// <summary>It went <see cref="StallLimit"/> without finishing a piece.</summary>
        Stalled = 2,

        /// <summary>The operator turned prepared copies off.</summary>
        TurnedOff = 3,
    }

    /// <summary>
    /// Follows a pass until FFmpeg exits, recording how far and how fast it got. Anything but
    /// <see cref="WatchOutcome.Exited"/> leaves FFmpeg running for the caller to stop.
    /// </summary>
    private async Task<WatchOutcome> WatchAsync(PreparedCopy copy, IRunningTranscode process, double start, CancellationToken cancellationToken)
    {
        var measuredAt = DateTimeOffset.UtcNow;
        var measured = start;
        var progressAt = measuredAt;
        while (!process.HasExited)
        {
            await Task.Delay(PollInterval, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (!settings.Current.Enabled)
            {
                return WatchOutcome.TurnedOff;
            }

            if (now - measuredAt < MeasureInterval)
            {
                continue;
            }

            var reached = start + store.PassSeconds(copy.Id);
            var elapsed = (now - measuredAt).TotalSeconds;
            if (reached > measured)
            {
                progressAt = now;
            }
            else if (now - progressAt > StallLimit)
            {
                return WatchOutcome.Stalled;
            }

            copy.RecordProgress(reached, reached > measured ? (reached - measured) / elapsed : null, now);
            await dbContext.SaveChangesAsync(cancellationToken);
            measured = reached;
            measuredAt = now;
        }

        return WatchOutcome.Exited;
    }

    /// <summary>Joins the pieces with the sound into the finished file, and records it ready.</summary>
    private async Task JoinAsync(
        PreparedCopy copy,
        MediaVersionSummary version,
        PlaybackPlan plan,
        IReadOnlyList<PreparedPiece> pieces,
        double videoStart,
        CancellationToken cancellationToken)
    {
        if (pieces.Count == 0 || store.WriteJoinList(copy.Id, pieces) is not { } list || store.PartPath(copy.Id) is not { } part)
        {
            await FailAsync(copy, "Converting it produced no video.", null, cancellationToken);
            return;
        }

        var tuning = transcoding.Current;
        var result = await assembler.AssembleAsync(
            new CopyAssembly(version.FullPath, list, part, copy.AudioStreamIndex, tuning.AudioBitrateKbps,
                AudioChannels(plan, version, copy.AudioStreamIndex), videoStart),
            JoinTimeout(version.Size),
            async (processId, startedAt) =>
            {
                // Recorded like a pass's FFmpeg, so a later run stops this one too if the host dies mid-join.
                copy.AttachProcess(processId, startedAt, DateTimeOffset.UtcNow);
                await dbContext.SaveChangesAsync(cancellationToken);
            },
            cancellationToken);
        if (!result.Succeeded)
        {
            var code = result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none";
            await StopPassAsync(copy, copy.PreparedSeconds, progressed: false, $"joining its pieces failed (exit code {code})", result.Diagnostics, cancellationToken);
            return;
        }

        await CompleteAsync(copy, cancellationToken);
    }

    /// <summary>Moves the joined file into place, clears what made it, and records the copy ready.</summary>
    private async Task CompleteAsync(PreparedCopy copy, CancellationToken cancellationToken)
    {
        if (store.Finish(copy.Id) is not { } size)
        {
            await StopPassAsync(copy, copy.PreparedSeconds, progressed: false, "the joined file was not where it was written", null, cancellationToken);
            return;
        }

        copy.Complete(size, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Prepared copy {CopyId} is ready ({Size} bytes).", copy.Id, size);
    }

    /// <summary>
    /// Ends a pass that did not finish: back in the queue with what it kept, or given up on once too many
    /// passes went nowhere. A pass the system stopped for memory after moving forward is not counted.
    /// </summary>
    private async Task StopPassAsync(
        PreparedCopy copy, double reached, bool progressed, string why, string? diagnostics, CancellationToken cancellationToken)
    {
        if (!progressed && copy.Attempts >= MaxAttempts)
        {
            await FailAsync(copy, $"It could not be made: {why}.", diagnostics, cancellationToken);
            return;
        }

        copy.RecordProgress(reached, null, DateTimeOffset.UtcNow);
        copy.Release(refund: progressed, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Prepared copy {CopyId} went back in the queue at {Reached:0} s: {Why}.", copy.Id, reached, why);
    }

    private async Task FailAsync(PreparedCopy copy, string failure, string? diagnostics, CancellationToken cancellationToken)
    {
        copy.Fail(failure, diagnostics, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        store.Remove(copy.Id);
        logger.LogWarning("Prepared copy {CopyId} failed: {Failure}", copy.Id, failure);
    }

    /// <summary>
    /// Whether the copy fits: within the operator's budget and the volume's free space, for its peak size
    /// while it is joined. Makes room first by removing the ready copies played longest ago, never one
    /// played in the last <see cref="InUseWindow"/>.
    /// </summary>
    private async Task<bool> EnsureRoomAsync(PreparedCopy copy, PlaybackPlan plan, CancellationToken cancellationToken)
    {
        var peak = (long)(EstimateBytes(copy.DurationSeconds, plan) * JoinFactor);
        var held = store.BytesOf(copy.Id);
        var budget = settings.Current.SpaceBytes;
        var cutoff = DateTimeOffset.UtcNow - InUseWindow;

        var ready = await dbContext.PreparedCopies.AsNoTracking()
            .Where(c => c.State == PreparedCopyState.Ready && c.Id != copy.Id)
            .Select(c => new { c.Id, Size = c.SizeBytes ?? 0, Used = c.LastPlayedAt ?? c.CompletedAt ?? c.RequestedAt })
            .ToListAsync(cancellationToken);
        var used = ready.Sum(c => c.Size);
        var free = store.FreeBytes();
        var candidates = ready.Where(c => c.Used < cutoff).OrderBy(c => c.Used).ToList();

        bool Fits(long usedBytes, long? freeBytes) =>
            usedBytes + peak <= budget && (freeBytes is not { } f || f + held - FreeReserveBytes >= peak);

        // Removing every copy that may go must be enough, or none goes: a copy that will not fit anyway is
        // no reason to throw away the ones that played.
        var evictable = candidates.Sum(c => c.Size);
        if (!Fits(used - evictable, free + evictable))
        {
            return false;
        }

        foreach (var candidate in candidates)
        {
            if (Fits(used, free))
            {
                break;
            }

            if (await copies.RemoveAsync(candidate.Id, "Its space was needed for a newer copy.", cancellationToken, notPlayedSince: cutoff))
            {
                used -= candidate.Size;
                free = store.FreeBytes();
            }
        }

        return Fits(used, free);
    }

    /// <summary>A generous guess at a copy's size: a constant-quality H.264 film at its height, plus the sound.</summary>
    internal static double EstimateBytes(double durationSeconds, PlaybackPlan plan)
    {
        var height = plan.TargetMaxHeight ?? PreparedCopyPlans.DefaultMaxHeight;
        var videoKbps = plan.TargetBitrateKbps ?? (height >= 1080 ? 8_000 : height >= 720 ? 4_500 : 2_500);
        const int AudioKbps = 640;
        return durationSeconds * (videoKbps + AudioKbps) * 1000 / 8;
    }

    /// <summary>The channel count the copy's sound is folded to: the operator's, and never more than 5.1 in a file meant to play everywhere.</summary>
    private static int? AudioChannels(PlaybackPlan plan, MediaVersionSummary version, int? audioIndex)
    {
        if (plan.AudioChannels is { } folded)
        {
            return folded;
        }

        var channels = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.StreamIndex == audioIndex)?.Channels;
        return channels is > 6 ? 6 : null;
    }

    /// <summary>Joining reads the pieces and the whole source once: a quarter of an hour, and more for a large file.</summary>
    private static TimeSpan JoinTimeout(long sourceBytes) =>
        TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(Math.Max(0, sourceBytes) / (20.0 * 1024 * 1024));

    private static int NextPieceNumber(IReadOnlyList<PreparedPiece> pieces) =>
        pieces.Count == 0
            ? 0
            : pieces.Max(p => int.TryParse(p.Name.AsSpan(4, p.Name.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0) + 1;

    private async Task<Guid?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        for (var tries = 0; tries < 5; tries++)
        {
            var next = await dbContext.PreparedCopies.AsNoTracking()
                .Where(c => c.State == PreparedCopyState.Queued)
                .OrderBy(c => c.RequestedAt)
                .ThenBy(c => c.Id)
                .Select(c => (Guid?)c.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is not Guid id)
            {
                return null;
            }

            // A conditional update is the claim: of two workers reading the same row, one moves it.
            var now = DateTimeOffset.UtcNow;
            var claimed = await dbContext.PreparedCopies
                .Where(c => c.Id == id && c.State == PreparedCopyState.Queued)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(c => c.State, PreparedCopyState.Preparing)
                        .SetProperty(c => c.ClaimedAt, now)
                        .SetProperty(c => c.UpdatedAt, now)
                        .SetProperty(c => c.Attempts, c => c.Attempts + 1)
                        .SetProperty(c => c.Version, c => c.Version + 1),
                    cancellationToken);
            if (claimed == 1)
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>Gives a claim back after a pass that threw. Never throws: the next start releases what this cannot.</summary>
    private async Task ReleaseQuietlyAsync(Guid copyId, bool refund)
    {
        try
        {
            dbContext.ChangeTracker.Clear();
            store.Commit(copyId);
            var copy = await dbContext.PreparedCopies.FirstOrDefaultAsync(c => c.Id == copyId, CancellationToken.None);
            if (copy?.State == PreparedCopyState.Preparing)
            {
                copy.Release(refund, DateTimeOffset.UtcNow);
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The claim on prepared copy {CopyId} could not be released; the next start releases it.", copyId);
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }
}
