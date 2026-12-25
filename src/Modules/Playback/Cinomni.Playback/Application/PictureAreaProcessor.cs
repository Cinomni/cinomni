using Cinomni.Library.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Finds the picture area of the oldest pending file: claims its row, samples it with
/// <see cref="IPictureAreaDetector"/>, and records the verdict. Every pass ends in a verdict or gives its
/// claim back, so the work survives a restart like a queued command would; a file that keeps failing is
/// given up on as <see cref="PictureAreaOutcome.Undetermined"/> after <see cref="MaxAttempts"/> passes,
/// and is then simply shown whole.
/// <para>
/// Viewers come first: while any conversion decodes and encodes video, no file is sampled, since both
/// decode on the same CPU. A remux, which only copies the video into new segments, does not hold it back.
/// A file a viewer started playing before it was looked at goes to the front of the queue, so the player
/// can still crop it during that session. The sampling runs outside any transaction; only the short save
/// of the verdict is one.
/// </para>
/// </summary>
public sealed class PictureAreaProcessor(
    PlaybackDbContext dbContext,
    ILibraryQuery library,
    IPictureAreaDetector detector,
    ActiveTranscodes transcodes,
    ILogger<PictureAreaProcessor> logger)
{
    internal const int MaxAttempts = 3;

    /// <summary>How many rows a claim tries before giving up for this tick, when another worker keeps winning.</summary>
    private const int MaxClaimTries = 5;

    /// <summary>
    /// Releases every claim. Called once when the worker starts: it is the only owner of claims in this
    /// process, so any claim still standing was left by a run that stopped mid-pass.
    /// </summary>
    public async Task ReleaseClaimsAsync(CancellationToken cancellationToken = default) =>
        await dbContext.PictureAreas
            .Where(row => row.ClaimedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ClaimedAt, (DateTimeOffset?)null), cancellationToken);

    /// <summary>
    /// Asks for every active file that has no row yet: a library imported before this existed, or a file
    /// whose import event was missed. Called once when the worker starts. A file already asked for or
    /// decided keeps its row. Returns how many were asked for.
    /// </summary>
    public async Task<int> RequestMissingAsync(CancellationToken cancellationToken = default)
    {
        var versions = await library.ListActiveVersionPathsAsync(cancellationToken);
        var known = (await dbContext.PictureAreas.AsNoTracking().Select(row => row.VersionId).ToListAsync(cancellationToken))
            .ToHashSet();
        var now = DateTimeOffset.UtcNow;
        var requested = 0;
        foreach (var version in versions.Where(v => !known.Contains(v.VersionId)))
        {
            await PictureAreaRequests.RequestAsync(dbContext, version.VersionId, version.AssetId, now, cancellationToken);
            requested++;
        }

        return requested;
    }

    /// <summary>
    /// Decides the next pending file: one a viewer is waiting on first, then the oldest. False when there
    /// was nothing to do, or it was not the time.
    /// </summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        if (transcodes.Reencoding().Count > 0)
        {
            return false;
        }

        var versionId = await ClaimNextAsync(cancellationToken);
        if (versionId is not Guid claimed)
        {
            return false;
        }

        try
        {
            await DecideAsync(claimed, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down is not this file's fault: the claim goes back without counting against it.
            await ReleaseAsync(claimed, refund: true);
            throw;
        }
        catch (Exception ex)
        {
            // Anything the pass did not turn into a verdict — the database refusing the save, say. The claim
            // goes back and counts, so the next tick retries and MaxAttempts bounds it.
            logger.LogWarning(ex, "The picture area of version {VersionId} could not be decided; it is retried.", claimed);
            await ReleaseAsync(claimed, refund: false);
        }

        return true;
    }

    private async Task DecideAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var row = await dbContext.PictureAreas.FirstAsync(r => r.VersionId == versionId, cancellationToken);
        var (verdict, frameWidth, frameHeight) = await JudgeAsync(row, cancellationToken);

        row.Decide(frameWidth, frameHeight, verdict, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Picture area of version {VersionId}: {Outcome} ({Reason}, {Samples} samples read).",
            versionId, verdict.Outcome, verdict.Reason, verdict.ValidSamples);
    }

    private async Task<(PictureAreaVerdict Verdict, int FrameWidth, int FrameHeight)> JudgeAsync(
        PictureArea row, CancellationToken cancellationToken)
    {
        if (row.Attempts > MaxAttempts)
        {
            return (Undetermined("attempts-exhausted"), 0, 0);
        }

        var asset = await library.GetAsync(new MediaAssetId(row.AssetId), cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id.Value == row.VersionId);
        if (asset?.Asset.State != MediaAssetState.Active || version is null)
        {
            return (Undetermined("asset-gone"), 0, 0);
        }

        var video = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
        if (video is not { Width: int width and > 0, Height: int height and > 0 })
        {
            return (Undetermined("no-video"), 0, 0);
        }

        var times = PictureAreaRules.SampleTimes(version.DurationSeconds);
        if (times.Count == 0)
        {
            return (Undetermined("no-duration"), width, height);
        }

        if (!detector.IsAvailable)
        {
            return (Undetermined("detector-unavailable"), width, height);
        }

        var samples = await detector.SampleAsync(version.FullPath, width, height, times, cancellationToken);
        return (PictureAreaRules.Decide(width, height, samples), width, height);
    }

    private static PictureAreaVerdict Undetermined(string reason) => new(PictureAreaOutcome.Undetermined, null, reason, 0);

    private async Task<Guid?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        for (var tries = 0; tries < MaxClaimTries; tries++)
        {
            var next = await dbContext.PictureAreas
                .AsNoTracking()
                .Where(row => row.State == PictureAreaOutcome.Pending && row.ClaimedAt == null)
                // A file someone is watching first, in the order they started; then the oldest request.
                .OrderBy(row => row.WantedAt == null)
                .ThenBy(row => row.WantedAt)
                .ThenBy(row => row.RequestedAt)
                .Select(row => (Guid?)row.VersionId)
                .FirstOrDefaultAsync(cancellationToken);
            if (next is not Guid versionId)
            {
                return null;
            }

            // A conditional update is the claim: of two workers reading the same row, one updates it and the
            // other updates nothing and tries the next.
            var now = DateTimeOffset.UtcNow;
            var claimed = await dbContext.PictureAreas
                .Where(row => row.VersionId == versionId && row.State == PictureAreaOutcome.Pending && row.ClaimedAt == null)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(row => row.ClaimedAt, now).SetProperty(row => row.Attempts, row => row.Attempts + 1),
                    cancellationToken);
            if (claimed == 1)
            {
                return versionId;
            }
        }

        return null;
    }

    /// <summary>
    /// Gives a claim back. Not cancellable, and never throws: it runs on the way out of a pass that is
    /// already failing or shutting down, and a claim it cannot release is released by the next start.
    /// </summary>
    private async Task ReleaseAsync(Guid versionId, bool refund)
    {
        try
        {
            dbContext.ChangeTracker.Clear();
            await dbContext.PictureAreas
                .Where(row => row.VersionId == versionId && row.ClaimedAt != null)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(row => row.ClaimedAt, (DateTimeOffset?)null)
                        .SetProperty(row => row.Attempts, row => refund && row.Attempts > 0 ? row.Attempts - 1 : row.Attempts),
                    CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The picture area claim on version {VersionId} could not be released; the next start releases it.",
                versionId);
        }
    }
}
