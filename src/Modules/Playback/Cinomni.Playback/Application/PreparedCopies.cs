using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// The questions a session and the sweep ask about prepared copies: is there one ready for this file and
/// track, how far along is one that is not, and asking for one when a stream fell behind. The making of a
/// copy is <see cref="PreparedCopyProcessor"/>'s.
/// </summary>
public sealed class PreparedCopies(
    PlaybackDbContext dbContext,
    PreparedCopyStore store,
    ILiveOptions<PreparedCopyOptions> settings,
    IStorageGuard guard,
    ILogger<PreparedCopies> logger)
{
    public bool Enabled => settings.Current.Enabled;

    /// <summary>
    /// Asks for a copy of a file and audio track, or again for one that failed or was removed. Nothing
    /// happens when copies are turned off, when one is already queued, being made or ready, or when the
    /// runtime is unknown — a copy cannot be estimated, or checked for completeness, without it. Never
    /// fails the caller: it runs on the way out of a stream that already failed.
    /// </summary>
    /// <returns>True when a copy was queued just now.</returns>
    public async Task<bool> RequestAsync(
        Guid versionId,
        Guid assetId,
        int? audioStreamIndex,
        Guid requestedBy,
        string reason,
        double durationSeconds,
        double? measuredSpeed,
        CancellationToken cancellationToken = default)
    {
        if (!settings.Current.Enabled || durationSeconds <= 0 || !double.IsFinite(durationSeconds))
        {
            return false;
        }

        // A volume below its floor takes no new copy: a copy is hours of writing that would only be abandoned
        // half done. The stream that asked is unaffected, and the sweep asks again once space is back.
        if (guard.Check(StorageArea.Prepared) is { Allowed: false } refusal)
        {
            logger.LogInformation("No prepared copy is queued for version {VersionId}: {Reason}.", versionId, refusal.Reason);
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var audioKey = audioStreamIndex ?? PreparedCopy.NoAudio;
        var speed = measuredSpeed is > 0 and var s && double.IsFinite(s) ? s : (double?)null;
        var trimmed = reason.Length <= PreparedCopy.ReasonMaxLength ? reason : reason[..PreparedCopy.ReasonMaxLength];

        // An insert that does nothing when the row exists: two streams of one file falling behind together
        // must not fail one save on the unique key.
        var inserted = await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO playback.prepared_copies
                (id, version_id, asset_id, audio_key, state, requested_by, reason, duration_seconds, prepared_seconds,
                 speed, attempts, requested_at, updated_at, version)
            VALUES ({Uuid7.New()}, {versionId}, {assetId}, {audioKey}, {nameof(PreparedCopyState.Queued)}, {requestedBy},
                    {trimmed}, {durationSeconds}, 0, {speed}, 0, {now}, {now}, 0)
            ON CONFLICT (version_id, audio_key) DO NOTHING
            """,
            cancellationToken);
        if (inserted == 1)
        {
            return true;
        }

        PreparedCopy? existing = null;
        try
        {
            existing = await dbContext.PreparedCopies
                .FirstOrDefaultAsync(c => c.VersionId == versionId && c.AudioKey == audioKey, cancellationToken);
            if (existing is null || !existing.RequestAgain(requestedBy, trimmed, durationSeconds, speed, now))
            {
                return false;
            }

            // Whatever a failed or removed copy left behind goes before the new one starts writing there.
            store.Remove(existing.Id);
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false; // somebody else asked again, or the worker moved it, in the meantime
        }
        finally
        {
            Detach(existing);
        }
    }

    /// <summary>
    /// The ready copy of a file and track, or null. A copy whose file is gone, or whose source changed size
    /// since it was made, is not one: it is removed here, and the file is played as if it never had one.
    /// </summary>
    public async Task<PreparedCopy?> ReadyAsync(
        Guid versionId, int? audioStreamIndex, long sourceSize, CancellationToken cancellationToken = default)
    {
        var audioKey = audioStreamIndex ?? PreparedCopy.NoAudio;
        var copy = await dbContext.PreparedCopies.AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.VersionId == versionId && c.AudioKey == audioKey && c.State == PreparedCopyState.Ready,
                cancellationToken);
        if (copy is null)
        {
            return null;
        }

        var stale = copy.SourceSize is { } size && size != sourceSize;
        if (!stale && store.FilePath(copy.Id) is not null)
        {
            return copy;
        }

        await RemoveAsync(copy.Id, stale ? "Its source file changed." : "Its file was missing.", cancellationToken);
        return null;
    }

    /// <summary>How far along a queued or preparing copy of this file and track is, or null when there is none.</summary>
    public async Task<PreparedCopyProgress?> ProgressAsync(
        Guid versionId, int? audioStreamIndex, CancellationToken cancellationToken = default)
    {
        var audioKey = audioStreamIndex ?? PreparedCopy.NoAudio;
        var queue = await dbContext.PreparedCopies.AsNoTracking()
            .Where(c => c.State == PreparedCopyState.Queued || c.State == PreparedCopyState.Preparing)
            .ToListAsync(cancellationToken);
        var copy = queue.FirstOrDefault(c => c.VersionId == versionId && c.AudioKey == audioKey);
        return copy is null ? null : PreparedCopyEstimate.Progress(copy, queue);
    }

    /// <summary>A viewer started the copy: it is the last to go when room is needed. Best effort.</summary>
    public async Task MarkPlayedAsync(Guid copyId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            // The version moves too, so a removal racing this play loses on the concurrency check.
            await dbContext.PreparedCopies
                .Where(c => c.Id == copyId && c.State == PreparedCopyState.Ready)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(c => c.LastPlayedAt, now).SetProperty(c => c.Version, c => c.Version + 1),
                    cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or System.Data.Common.DbException)
        {
            logger.LogWarning(ex, "Could not record that prepared copy {CopyId} was played.", copyId);
        }
    }

    /// <summary>
    /// Removes a copy: the row says so first and is saved, then its files go — a crash in between leaves a
    /// directory that no live copy names, which the worker's reconciliation removes.
    /// </summary>
    /// <param name="notPlayedSince">
    /// When set, a copy started at or after it is left alone: making room must never take a copy from under
    /// a viewer who started it after the candidates were read.
    /// </param>
    public async Task<bool> RemoveAsync(
        Guid copyId, string reason, CancellationToken cancellationToken = default, DateTimeOffset? notPlayedSince = null)
    {
        // Read and saved on its own, and let go after: a caller may be holding another copy in the same
        // context, mid-conversion, and must keep it.
        PreparedCopy? copy = null;
        try
        {
            copy = await dbContext.PreparedCopies.FirstOrDefaultAsync(c => c.Id == copyId, cancellationToken);
            if (copy is null
                || copy.State == PreparedCopyState.Preparing
                || (notPlayedSince is { } cutoff && copy.LastPlayedAt >= cutoff)
                || !copy.Remove(reason, DateTimeOffset.UtcNow))
            {
                return false;
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            Detach(copy);
        }

        store.Remove(copyId);
        logger.LogInformation("Removed prepared copy {CopyId}: {Reason}", copyId, reason);
        return true;
    }

    private void Detach(PreparedCopy? copy)
    {
        if (copy is not null)
        {
            dbContext.Entry(copy).State = EntityState.Detached;
        }
    }
}
