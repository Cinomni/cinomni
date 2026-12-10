using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Application;

/// <summary>
/// Records that a version's picture area is wanted. An insert that does nothing when the row exists, not
/// a tracked <c>Add</c>: two sessions starting together, or a session racing the import's command, would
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
}
