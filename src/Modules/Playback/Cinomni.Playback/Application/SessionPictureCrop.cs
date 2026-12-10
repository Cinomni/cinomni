using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Application;

/// <summary>
/// What a player asks again, during a session that started before its file was looked at: whether the
/// black bars have been found since, and the picture to crop to if so. Read-only. The same checks as
/// every other read of a session: only its own viewer, and only while they may still see the title.
/// The answer never changes how the stream itself is cropped — that was settled when the session opened.
/// </summary>
public sealed class SessionPictureCrop(PlaybackDbContext dbContext, IContentAccess access, ILibraryQuery library)
{
    /// <summary>The session's picture crop, or null when there is no such session for this viewer.</summary>
    public async Task<PictureCropView?> GetAsync(
        Viewer viewer, PlaybackSessionId sessionId, CancellationToken cancellationToken = default)
    {
        var session = await dbContext.Sessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId.Value, cancellationToken);
        if (session is null
            || session.UserId != viewer.UserId
            || session.WorkId is not { } workId
            || !await access.CanSeeWorkAsync(viewer, workId, cancellationToken))
        {
            return null;
        }

        var plan = session.Plan;
        var row = await dbContext.PictureAreas
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.VersionId == session.VersionId, cancellationToken);

        // The frame size only matters once there is an area to check it against.
        int? width = null;
        int? height = null;
        if (row?.State == PictureAreaOutcome.Detected)
        {
            var asset = await library.GetAsync(new MediaAssetId(session.AssetId), cancellationToken);
            var video = asset?.Versions
                .FirstOrDefault(v => v.Id.Value == session.VersionId)?.Streams
                .FirstOrDefault(s => s.Type == MediaStreamType.Video);
            width = video?.Width;
            height = video?.Height;
        }

        return PictureAreaRules.Present(
            row,
            width,
            height,
            plan.BurnInSubtitleIndex,
            croppedInStream: plan.StreamCrop is not null,
            reencodes: session.Method == PlaybackMethod.Transcode);
    }
}
