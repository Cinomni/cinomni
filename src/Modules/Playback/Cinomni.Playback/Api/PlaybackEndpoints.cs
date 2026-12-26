using System.Globalization;
using System.Security.Claims;
using Cinomni.Playback.Application;
using Cinomni.Kernel.Security;
using Cinomni.Playback.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Playback.Api;

/// <summary>
/// HTTP surface of the Playback module: request a session (get the explainable plan + stream URL),
/// report progress, stop, and serve the media — the file itself for Direct Play or the HLS
/// manifest/segments for a transcode. Every route is authenticated; the caller's identity comes from
/// the token, and a session only serves its own user.
/// </summary>
public static class PlaybackEndpoints
{
    /// <summary>Upper bound on a batch progress lookup — a season, generously, not an unbounded scan.</summary>
    private const int MaxProgressAssetsPerRequest = 200;

    /// <summary>"Continue watching" rows returned when the caller does not ask for a number.</summary>
    private const int DefaultInProgress = 20;

    private const int DefaultContinue = 12;

    private const int DefaultHistory = 20;

    public static IEndpointRouteBuilder MapPlaybackEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/playback").RequireAuthorization();

        group.MapPost("/sessions", async (
            RequestPlaybackBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            HttpContext httpContext,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            if (body.Capability is not { Containers: not null, VideoCodecs: not null, AudioCodecs: not null })
            {
                return Results.BadRequest(new
                {
                    error = "playback.invalid_capability",
                    message = "Say what the player can play: capability needs containers, videoCodecs and audioCodecs.",
                });
            }

            var result = await commands.RequestPlaybackAsync(
                viewer, body.AssetId, body.Capability, body.Preferences, cancellationToken,
                body.Continues is { } earlier ? new PlaybackContinuation(new PlaybackSessionId(earlier.SessionId), earlier.Automatic) : null);
            if (result.IsFailure)
            {
                var envelope = new { error = result.Error.Code, message = result.Error.Message };
                switch (result.Error.Code)
                {
                    case PlaybackErrors.AssetNotFound:
                        return Results.NotFound(envelope);
                    case PlaybackErrors.TranscodeLimit:
                        // A full node or account is a "not now", not a "never": the same request succeeds
                        // once a stream ends. A stream stopped by its viewer frees its slot at once; one
                        // left behind is reclaimed by the sweep, which runs this often.
                        httpContext.Response.Headers.RetryAfter =
                            ((int)TranscodeReaper.Interval.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                        return Results.Json(envelope, statusCode: StatusCodes.Status429TooManyRequests);
                    case PlaybackErrors.StorageLow:
                        // Not now: the same request works once space is back. The reaper's pace is a
                        // reasonable time to look again.
                        httpContext.Response.Headers.RetryAfter =
                            ((int)TranscodeReaper.Interval.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                        return Results.Json(envelope, statusCode: StatusCodes.Status503ServiceUnavailable);
                    case PlaybackErrors.StreamEnded:
                        // The viewer's own later decision stands until they say otherwise.
                        return Results.Conflict(envelope);
                    case PlaybackErrors.Preparing:
                        // Not now, but not a refusal of this viewer either: the file is being prepared, and
                        // the message says for how long.
                        return Results.Conflict(envelope);
                    default:
                        return Results.UnprocessableEntity(envelope);
                }
            }

            return Results.Ok(ToTicketDto(result.Value));
        });

        group.MapPost("/sessions/{id:guid}/progress", async (
            Guid id,
            ProgressBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var hasStream = await commands.ReportProgressAsync(
                viewer, new PlaybackSessionId(id), body.PositionTicks, body.DurationTicks, body.IsPaused, cancellationToken,
                body.Sequence, body.IsHidden);
            // The report itself went well either way: the position is kept.
            return hasStream ? Results.NoContent() : Results.Ok(new { streamEnded = true });
        });

        // The viewer switched subtitles in the player; recorded so the title remembers the choice.
        group.MapPut("/sessions/{id:guid}/subtitle", async (
            Guid id,
            SubtitleChoiceBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var chosen = await commands.ChooseSubtitleAsync(
                viewer, new PlaybackSessionId(id), body.SubtitleStreamIndex, cancellationToken);
            return chosen ? Results.NoContent() : Results.NotFound();
        });

        group.MapPost("/sessions/{id:guid}/stop", async (
            Guid id,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await commands.StopPlaybackAsync(userId, new PlaybackSessionId(id), cancellationToken);
            return Results.NoContent();
        });

        // What a viewer refused for want of a slot can do about it: see which of their own streams hold one, and
        // end one of them. Only ever the caller's: a full server says no more than that it is full.
        group.MapGet("/streams", async (ClaimsPrincipal principal, IPlaybackQuery query, CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var streams = await query.GetHeldStreamsAsync(userId, cancellationToken);
            return Results.Ok(streams.Select(stream => new
            {
                sessionId = stream.SessionId.Value,
                assetId = stream.AssetId,
                isPaused = stream.IsPaused,
                startedAt = stream.StartedAt,
                silentSeconds = (int)stream.Silent.TotalSeconds,
            }));
        });

        group.MapDelete("/streams/{sessionId:guid}", async (
            Guid sessionId,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            // The same answer for one that is over, one that never was and one that is somebody else's.
            await commands.EndStreamAsync(userId, new PlaybackSessionId(sessionId), cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/sessions/{id:guid}", async (
            Guid id,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var detail = await query.GetSessionAsync(viewer, new PlaybackSessionId(id), cancellationToken);
            return detail is null ? Results.NotFound() : Results.Ok(ToDetailDto(detail));
        });

        // Asked again by a player whose session started before the file's black bars were looked at:
        // whether they have been found since. Read-only, and only ever the caller's own session.
        group.MapGet("/sessions/{id:guid}/picture-area", async (
            Guid id,
            HttpContext http,
            ClaimsPrincipal principal,
            SessionPictureCrop crops,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var crop = await crops.GetAsync(viewer, new PlaybackSessionId(id), cancellationToken);
            if (crop is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(new { pictureCrop = crop.Crop.ToString(), pictureArea = ToAreaDto(crop.Area) });
        });

        group.MapGet("/progress/{assetId:guid}", async (
            Guid assetId,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var progress = await query.GetProgressAsync(viewer, assetId, cancellationToken);
            return progress is null ? Results.NoContent() : Results.Ok(progress);
        });

        // Batch form of the route above: the per-episode UI needs the watched flag of a whole season in
        // one call. Repeated query parameter: ?assetIds=<guid>&assetIds=<guid>.
        group.MapGet("/progress", async (
            Guid[]? assetIds,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var requested = assetIds ?? [];
            if (requested.Length > MaxProgressAssetsPerRequest)
            {
                return Results.UnprocessableEntity(
                    new { error = $"At most {MaxProgressAssetsPerRequest} assets may be requested at once." });
            }

            var progress = await query.GetProgressForAssetsAsync(viewer, requested, cancellationToken);
            return Results.Ok(progress);
        });

        // "Continue watching": the caller's started, unfinished items, most recent first.
        group.MapGet("/in-progress", async (
            int? limit,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var items = await query.GetInProgressAsync(viewer, limit ?? DefaultInProgress, cancellationToken);
            return Results.Ok(items);
        });

        group.MapGet("/next-up/{workId:guid}", async (
            Guid workId,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var nextUp = await query.GetNextUpAsync(viewer, workId, cancellationToken);
            return nextUp is null ? Results.NoContent() : Results.Ok(nextUp);
        });

        // What follows this file, whether or not its last report landed: the player asks as playback ends.
        group.MapGet("/next-after/{assetId:guid}", async (
            Guid assetId,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var next = await query.GetNextAfterAsync(viewer, assetId, cancellationToken);
            return next is null ? Results.NoContent() : Results.Ok(next);
        });

        // The other side of it, for the player's "previous episode" button.
        group.MapGet("/previous-before/{assetId:guid}", async (
            Guid assetId,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var previous = await query.GetPreviousBeforeAsync(viewer, assetId, cancellationToken);
            return previous is null ? Results.NoContent() : Results.Ok(previous);
        });

        // "Continue watching" with episodes named and next-up tiles; the older /in-progress stays as it was.
        group.MapGet("/continue", async (
            int? limit,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await query.GetContinueWatchingAsync(viewer, limit ?? DefaultContinue, cancellationToken));
        });

        // Watched state of a page of works, for the badge on each card.
        group.MapGet("/watch-states", async (
            Guid[]? workIds,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var requested = workIds ?? [];
            return requested.Length > MaxProgressAssetsPerRequest
                ? Results.UnprocessableEntity(new
                {
                    error = "playback.too_many",
                    message = $"At most {MaxProgressAssetsPerRequest} works may be asked about at once.",
                })
                : Results.Ok(await query.GetWatchStatesAsync(viewer, requested, cancellationToken));
        });

        group.MapPut("/progress/{assetId:guid}/watched", async (
            Guid assetId,
            WatchedBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var changed = await commands.SetPlayedAsync(viewer, [assetId], body.Played, cancellationToken);
            return changed.Count == 0
                ? Results.NotFound(new { error = PlaybackErrors.AssetNotFound, message = "No such title was found." })
                : Results.Ok(changed[0]);
        });

        group.MapPost("/progress/watched", async (
            WatchedBatchBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var requested = body.AssetIds ?? [];
            if (requested.Length > MaxProgressAssetsPerRequest)
            {
                return Results.UnprocessableEntity(new
                {
                    error = "playback.too_many",
                    message = $"At most {MaxProgressAssetsPerRequest} titles may be changed at once.",
                });
            }

            return Results.Ok(await commands.SetPlayedAsync(viewer, requested, body.Played, cancellationToken));
        });

        group.MapGet("/history", async (
            int? limit,
            string? cursor,
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await query.GetHistoryAsync(viewer, limit ?? DefaultHistory, cursor, cancellationToken));
        });

        group.MapDelete("/history/{assetId:guid}", async (
            Guid assetId,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            await commands.RemoveFromHistoryAsync(userId, [assetId], cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/history/remove", async (
            HistoryRemovalBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var requested = body.AssetIds ?? [];
            if (requested.Length > MaxProgressAssetsPerRequest)
            {
                return Results.UnprocessableEntity(new
                {
                    error = "playback.too_many",
                    message = $"At most {MaxProgressAssetsPerRequest} titles may be removed at once.",
                });
            }

            await commands.RemoveFromHistoryAsync(userId, requested, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/settings", async (
            ClaimsPrincipal principal,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await query.GetSettingsAsync(userId, cancellationToken));
        });

        group.MapPut("/settings", async (
            PlaybackSettingsBody body,
            ClaimsPrincipal principal,
            IPlaybackSessionCommands commands,
            IPlaybackQuery query,
            CancellationToken cancellationToken) =>
        {
            if (CurrentUserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var saved = await commands.SaveSettingsAsync(
                userId, new PlaybackSettingsView(body.AudioLanguage, body.SubtitleMode, body.SubtitleLanguage, body.AutoplayNext), cancellationToken);
            return saved.IsFailure
                ? Results.UnprocessableEntity(new { error = saved.Error.Code, message = saved.Error.Message })
                : Results.Ok(await query.GetSettingsAsync(userId, cancellationToken));
        });

        group.MapGet("/sessions/{id:guid}/stream", async (
            Guid id,
            ClaimsPrincipal principal,
            PlaybackStreamer streamer,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var file = await streamer.ResolveDirectFileAsync(viewer, new PlaybackSessionId(id), cancellationToken);
            return file is null
                ? Results.NotFound()
                : Results.File(file.Path, file.ContentType, enableRangeProcessing: true);
        });

        // A subtitle track as WebVTT. Fetched by the web client with its Authorization header, never with
        // a token in the URL: unlike the stream, nothing forces this one through a media element.
        group.MapGet("/sessions/{id:guid}/subtitles/{index:int}", async (
            Guid id,
            int index,
            HttpContext http,
            ClaimsPrincipal principal,
            PlaybackSubtitles subtitles,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var vtt = await subtitles.GetWebVttAsync(viewer, new PlaybackSessionId(id), index, cancellationToken);
            if (vtt is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "private, no-store";
            return Results.Text(vtt, "text/vtt; charset=utf-8");
        });

        group.MapGet("/sessions/{id:guid}/hls/{file}", async (
            Guid id,
            string file,
            HttpContext http,
            ClaimsPrincipal principal,
            PlaybackStreamer streamer,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var resolved = await streamer.ResolveHlsFileAsync(viewer, new PlaybackSessionId(id), file, cancellationToken);
            if (resolved is null)
            {
                return Results.NotFound();
            }

            if (IsPlaylist(file))
            {
                // It grows while the video is prepared, and for native HLS it holds a credential: the
                // segments must carry the token the playlist was fetched with. Nothing may keep it.
                var playlist = HlsPlaylist.StartAtTheBeginning(await File.ReadAllTextAsync(resolved.Path, cancellationToken));
                http.Response.Headers.CacheControl = "no-store";
                return Results.Text(
                    QueryTokenFor(http.Request) is { } token ? HlsPlaylist.CarryQueryToken(playlist, token) : playlist,
                    resolved.ContentType);
            }

            return Results.File(resolved.Path, resolved.ContentType, enableRangeProcessing: true);
        });

        return endpoints;
    }

    /// <summary>
    /// The query token a playlist request authenticated with, or null. With an <c>Authorization</c>
    /// header the header is what authenticated (it wins over the query), so a query value alongside it
    /// proves nothing and is never copied into the answer.
    /// </summary>
    private static string? QueryTokenFor(HttpRequest request)
    {
        if (request.Headers.Authorization.Count > 0)
        {
            return null;
        }

        var token = request.Query["access_token"].ToString();
        return string.IsNullOrEmpty(token) ? null : token;
    }

    private static bool IsPlaylist(string file) => file.EndsWith(".m3u8", StringComparison.Ordinal);

    private static Guid? CurrentUserId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static object ToTicketDto(PlaybackTicket ticket) => new
    {
        sessionId = ticket.SessionId.ToString(),
        method = ticket.Method.ToString(),
        streamUrl = StreamUrl(ticket),
        resumePositionTicks = ticket.ResumePositionTicks,
        selection = new { audio = ticket.Selection.AudioStreamIndex, subtitle = ticket.Selection.SubtitleStreamIndex },
        plan = ToPlanDto(ticket.Plan),
        media = ticket.Media is { } media ? ToMediaDto(ticket.SessionId, media) : null,
    };

    private static object ToMediaDto(PlaybackSessionId sessionId, PlaybackMediaView media) => new
    {
        audioTracks = media.AudioTracks.Select(t => new
        {
            index = t.StreamIndex,
            language = t.Language,
            codec = t.Codec,
            channels = t.Channels,
            isDefault = t.IsDefault,
        }),
        subtitleTracks = media.SubtitleTracks.Select(t => new
        {
            index = t.StreamIndex,
            language = t.Language,
            codec = t.Codec,
            isForced = t.IsForced,
            isDefault = t.IsDefault,
            isExternal = t.IsExternal,
            // Only a track the server can hand over as text gets a URL; a picture track is listed, unplayable.
            url = t.CanDisplay
                ? $"/api/playback/sessions/{sessionId}/subtitles/{t.StreamIndex.ToString(CultureInfo.InvariantCulture)}"
                : null,
            canBurnIn = t.CanBurnIn,
        }),
        qualities = media.Qualities.Select(q => new
        {
            id = q.Id,
            maxWidth = q.MaxWidth,
            maxHeight = q.MaxHeight,
            maxBitrateKbps = q.MaxBitrateKbps,
        }),
        quality = media.Quality,
        streamOffsetTicks = media.StreamOffsetTicks,
        durationTicks = media.DurationTicks,
        burnedInSubtitle = media.BurnedInSubtitle,
        pictureArea = ToAreaDto(media.PictureArea),
        pictureCrop = media.PictureCrop.ToString(),
    };

    private static object? ToAreaDto(PictureAreaView? area) => area is null
        ? null
        : new { left = area.Left, top = area.Top, width = area.Width, height = area.Height };

    private static string StreamUrl(PlaybackTicket ticket) => ticket.Method == PlaybackMethod.DirectPlay
        ? $"/api/playback/sessions/{ticket.SessionId}/stream"
        : $"/api/playback/sessions/{ticket.SessionId}/hls/manifest.m3u8";

    private static object ToDetailDto(PlaybackSessionDetail detail) => new
    {
        session = new
        {
            id = detail.Session.Id.ToString(),
            userId = detail.Session.UserId.ToString(),
            assetId = detail.Session.AssetId.ToString(),
            state = detail.Session.State.ToString(),
            method = detail.Session.Method.ToString(),
            positionTicks = detail.Session.PositionTicks,
            endReason = detail.Session.EndReason?.ToString(),
            // What the player shows when the stream stopped, worded for the viewer; null when the session
            // did not fail or the failure has nothing useful to say.
            failure = detail.Session.Failure is { } failure
                ? new { code = failure.Code, message = failure.Message }
                : null,
        },
        selection = new { audio = detail.Selection.AudioStreamIndex, subtitle = detail.Selection.SubtitleStreamIndex },
        plan = ToPlanDto(detail.Plan),
    };

    private static object ToPlanDto(PlaybackPlanView plan) => new
    {
        method = plan.Method.ToString(),
        transcodeReasons = plan.TranscodeReasons,
        decisions = plan.Decisions.Select(d => new
        {
            property = d.Property,
            expected = d.Expected,
            actual = d.Actual,
            verdict = d.Verdict,
        }),
        backend = plan.Backend.ToString(),
        accelerationReasons = plan.AccelerationReasons,
        decodeAccelerated = plan.DecodeAccelerated,
        targetMaxWidth = plan.TargetMaxWidth,
        targetMaxHeight = plan.TargetMaxHeight,
        targetBitrateKbps = plan.TargetBitrateKbps,
        outputCodec = plan.OutputCodec?.ToString(),
        toneMapped = plan.ToneMapped,
        burnInSubtitleIndex = plan.BurnInSubtitleIndex,
        audioChannels = plan.AudioChannels,
        streamCrop = plan.StreamCrop is { } crop
            ? new { x = crop.X, y = crop.Y, width = crop.Width, height = crop.Height }
            : null,
    };
}

/// <summary>
/// Body of a playback request: the asset, what the client can play, and — optionally — what the viewer
/// chose (track, quality, where to start) and the caller's session this one takes over from.
/// </summary>
public sealed record RequestPlaybackBody(
    Guid AssetId, ClientCapability? Capability, PlaybackPreferences? Preferences = null, ContinuesBody? Continues = null);

/// <summary>The session a player is moving on from, and whether it does so by itself or because its viewer chose to.</summary>
public sealed record ContinuesBody(Guid SessionId, bool Automatic = false);

/// <summary>Body of a subtitle switch: the subtitle stream now shown, or null for none.</summary>
public sealed record SubtitleChoiceBody(int? SubtitleStreamIndex);

/// <summary>Body of a progress report: the client's position, the total runtime, and pause state.</summary>
/// <param name="Sequence">
/// Optional counter the client raises with every report of a session. A report whose number is not above the
/// last applied one is a repeat or arrived late, and is left out, so a slow request cannot undo a newer one.
/// </param>
/// <param name="IsHidden">
/// Whether the player's page is out of sight (another tab, a locked phone). Absent, nothing is concluded from the
/// client's silence before the whole idle timeout.
/// </param>
public sealed record ProgressBody(
    long PositionTicks, long DurationTicks, bool IsPaused, long? Sequence = null, bool? IsHidden = null);

/// <summary>Body of a mark watched / unwatched request for one file.</summary>
public sealed record WatchedBody(bool Played);

/// <summary>Body of a batch mark: the files (a season, say) and the state to give them.</summary>
public sealed record WatchedBatchBody(Guid[]? AssetIds, bool Played);

/// <summary>Body of a batch removal from history.</summary>
public sealed record HistoryRemovalBody(Guid[]? AssetIds);

/// <summary>Body of the playback settings a viewer saves.</summary>
public sealed record PlaybackSettingsBody(string? AudioLanguage, SubtitleMode SubtitleMode, string? SubtitleLanguage, bool AutoplayNext);
