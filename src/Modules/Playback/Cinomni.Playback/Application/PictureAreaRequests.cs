using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Application;

/// <summary>
/// Records that a version's picture area is wanted. Inserts that do nothing when the row exists, not a
/// tracked <c>Add</c>: two sessions starting together, or a session racing the import's command, would
/// otherwise fail one save on the primary key, and a session must never fail over this.
/// </summary>
internal static class PictureAreaRequests
{
    public static async Task RequestAsync(
        PlaybackDbContext dbContext, Guid versionId, Guid assetId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO playback.picture_areas (version_id, asset_id, state, valid_samples, attempts, requested_at)
            VALUES ({versionId}, {assetId}, {nameof(PictureAreaOutcome.Pending)}, 0, 0, {now})
            ON CONFLICT (version_id) DO NOTHING
            """,
            cancellationToken);

    /// <summary>
    /// Records that a viewer is playing the file now: it is asked for if it was not, and a pending row
    /// is moved to the front of the queue. The first viewer's time is kept, so a file watched again and
    /// again does not keep pushing back one somebody started earlier. A decided row is left as it is.
    /// </summary>
    public static async Task WantAsync(
        PlaybackDbContext dbContext, Guid versionId, Guid assetId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO playback.picture_areas (version_id, asset_id, state, valid_samples, attempts, requested_at, wanted_at)
            VALUES ({versionId}, {assetId}, {nameof(PictureAreaOutcome.Pending)}, 0, 0, {now}, {now})
            ON CONFLICT (version_id) DO UPDATE SET wanted_at = EXCLUDED.wanted_at
            WHERE picture_areas.state = {nameof(PictureAreaOutcome.Pending)} AND picture_areas.wanted_at IS NULL
            """,
            cancellationToken);
}
