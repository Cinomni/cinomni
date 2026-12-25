using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Application;

/// <summary>
/// Read model over playback sessions and per-(user,asset) resume progress. "Next up" is the one query
/// that reaches outside the playback schema: the episode <em>ordering</em> belongs to Catalog and the
/// mapping from an episode to a playable file belongs to Library, both read by interface only.
/// </summary>
public sealed class PlaybackQuery(
    PlaybackDbContext dbContext,
    ICatalogQuery catalog,
    ICatalogSeriesQuery series,
    IContentAccess access,
    ILibraryQuery library,
    ActiveTranscodes transcodes) : IPlaybackQuery
{
    /// <summary>Season 0 is the specials bucket; "next up" walks the numbered seasons only.</summary>
    private const int SpecialsSeasonNumber = 0;

    /// <summary>The most "continue watching" rows one request may ask for.</summary>
    public const int MaxInProgress = 50;

    /// <summary>How many recent unfinished rows are read to fill one "continue watching" page.</summary>
    private const int InProgressScan = 200;

    private static readonly long ResumeFloorTicks = PlaybackProgress.ResumeFloorWithoutRuntime.Ticks;

    /// <summary>The most works "continue watching" resolves episodes for; each series costs one catalog read.</summary>
    public const int MaxContinue = 24;

    /// <summary>The most entries one history page holds.</summary>
    public const int MaxHistoryPage = 30;

    public async Task<PlaybackSessionDetail?> GetSessionAsync(
        Viewer viewer,
        PlaybackSessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        var session = await dbContext.Sessions
            .AsNoTracking()
            .Include(s => s.TranscodeJobs)
            .FirstOrDefaultAsync(s => s.Id == sessionId.Value && s.UserId == viewer.UserId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        // A session of a title that has since been hidden from this viewer is answered like one that
        // never existed; a row with no work to check is not theirs to read either.
        if (!viewer.IsAdministrator
            && (session.WorkId is not { } sessionWork || !await access.CanSeeWorkAsync(viewer, sessionWork, cancellationToken)))
        {
            return null;
        }

        var (copy, copyReady) = session.EndReason == PlaybackEndReason.TooSlow
            ? await CopyOfAsync(session, cancellationToken)
            : (null, false);
        var summary = new PlaybackSessionSummary(
            new PlaybackSessionId(session.Id), session.UserId, session.AssetId, session.State, session.Method,
            session.PositionTicks, session.EndReason, PlaybackFailureExplainer.Explain(session, copy, copyReady));
        return new PlaybackSessionDetail(
            summary,
            session.Plan.ToView(),
            new StreamSelectionView(session.AudioStreamIndex, session.SubtitleStreamIndex));
    }

    public async Task<IReadOnlyList<HeldStreamView>> GetHeldStreamsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var held = transcodes.HeldBy(userId);
        var ids = held.Select(slot => slot.SessionId).ToList();
        var sessions = await dbContext.Sessions
            .AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.UserId == userId)
            .Select(s => new { s.Id, s.AssetId, s.State, s.StartedAt })
            .ToDictionaryAsync(s => s.Id, cancellationToken);

        // One that is still starting has no row yet: it is left out until there is something to say about it.
        return [.. held
            .Where(slot => sessions.ContainsKey(slot.SessionId))
            .Select(slot => (Slot: slot, Session: sessions[slot.SessionId]))
            .Select(stream => new HeldStreamView(
                new PlaybackSessionId(stream.Session.Id), stream.Session.AssetId,
                stream.Session.State == PlaybackState.Paused, stream.Session.StartedAt, stream.Slot.Silent))];
    }

    /// <summary>Where the copy of the session's file and track stands: being prepared, ready, or neither.</summary>
    private async Task<(PreparedCopyProgress? Progress, bool Ready)> CopyOfAsync(
        PlaybackSession session, CancellationToken cancellationToken)
    {
        var audioKey = session.AudioStreamIndex ?? PreparedCopy.NoAudio;
        var copy = await dbContext.PreparedCopies.AsNoTracking()
            .FirstOrDefaultAsync(c => c.VersionId == session.VersionId && c.AudioKey == audioKey, cancellationToken);
        if (copy is null || !(copy.IsInProgress || copy.State == PreparedCopyState.Ready))
        {
            return (null, false);
        }

        if (copy.State == PreparedCopyState.Ready)
        {
            return (null, true);
        }

        var queue = await dbContext.PreparedCopies.AsNoTracking()
            .Where(c => c.State == PreparedCopyState.Queued || c.State == PreparedCopyState.Preparing)
            .ToListAsync(cancellationToken);
        return (PreparedCopyEstimate.Progress(copy, queue), false);
    }

    public async Task<PlaybackProgressView?> GetProgressAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default) =>
        (await GetProgressForAssetsAsync(viewer, [assetId], cancellationToken)).FirstOrDefault();

    public async Task<IReadOnlyList<PlaybackProgressView>> GetProgressForAssetsAsync(
        Viewer viewer,
        IReadOnlyList<Guid> assetIds,
        CancellationToken cancellationToken = default)
    {
        var rows = await OwnProgressAsync(viewer.UserId, assetIds, cancellationToken);
        if (rows.Count == 0 || viewer.IsAdministrator)
        {
            return rows.Select(ToView).ToList();
        }

        // Hidden is missing: the viewer's own rows for titles they cannot see any more are not reported.
        var visible = await access.FilterWorksAsync(
            viewer, rows.Where(p => p.WorkId is not null).Select(p => p.WorkId!.Value).Distinct().ToList(), cancellationToken);
        return rows.Where(p => p.WorkId is { } work && visible.Contains(work)).Select(ToView).ToList();
    }

    /// <summary>
    /// The viewer's rows with no access filter: for the callers that already checked access to the work
    /// the assets belong to.
    /// </summary>
    private async Task<List<PlaybackProgress>> OwnProgressAsync(
        Guid userId, IReadOnlyList<Guid> assetIds, CancellationToken cancellationToken) =>
        assetIds.Count == 0
            ? []
            : await dbContext.Progress
                .AsNoTracking()
                .Where(p => p.UserId == userId && assetIds.Contains(p.AssetId))
                .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<PlaybackProgressView>> GetInProgressAsync(
        Viewer viewer,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, MaxInProgress);

        // Read past the page: rows for titles the viewer lost access to are dropped after the read, and
        // the page should still come back full when there are enough others. Bounded, so a viewer with
        // years of abandoned starts costs one capped scan, not the table.
        var rows = await dbContext.Progress
            .AsNoTracking()
            .Where(p => p.UserId == viewer.UserId && !p.Played && p.PositionTicks > 0 && p.WorkId != null
                && (p.DurationTicks > 0 || p.PositionTicks >= ResumeFloorTicks))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(InProgressScan)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var visible = await access.FilterWorksAsync(
            viewer, rows.Select(p => p.WorkId!.Value).Distinct().ToList(), cancellationToken);

        return rows
            .Where(p => visible.Contains(p.WorkId!.Value))
            .Take(take)
            .Select(ToView)
            .ToList();
    }

    public async Task<NextUpView?> GetNextUpAsync(Viewer viewer, Guid workId, CancellationToken cancellationToken = default)
    {
        // Before anything is read: the answer names episodes and their titles, so a hidden series must
        // answer as though it did not exist.
        if (!await access.CanSeeWorkAsync(viewer, workId, cancellationToken))
        {
            return null;
        }

        var userId = viewer.UserId;
        var work = await catalog.GetByIdAsync(new WorkId(workId), cancellationToken);
        if (work is null || work.Kind != WorkKind.Series)
        {
            return null; // a movie has no next episode
        }

        var episodes = await series.GetAllEpisodesAsync(new WorkId(workId), cancellationToken);
        var ordered = Ordered(episodes.Where(e => e.SeasonNumber != SpecialsSeasonNumber));
        if (ordered.Count == 0)
        {
            return null;
        }

        // One round trip for the whole series, then one for the progress of the assets it found.
        var assetByUnit = await AssetByUnitAsync(ordered, cancellationToken);
        if (assetByUnit.Count == 0)
        {
            return null; // nothing playable yet
        }

        var progressByAsset = (await OwnProgressAsync(userId, [.. assetByUnit.Values], cancellationToken))
            .Select(ToView).ToDictionary(p => p.AssetId);

        var choice = NextEpisodes.NextUp(ordered, assetByUnit, progressByAsset);
        return choice is null ? null : ToNextUp(workId, choice);
    }

    public Task<NextUpView?> GetNextAfterAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default) =>
        NeighbourAsync(viewer, assetId, previous: false, cancellationToken);

    public Task<NextUpView?> GetPreviousBeforeAsync(Viewer viewer, Guid assetId, CancellationToken cancellationToken = default) =>
        NeighbourAsync(viewer, assetId, previous: true, cancellationToken);

    /// <summary>The episode with a file on one side of this file's, in the order of its own kind (numbered or special).</summary>
    private async Task<NextUpView?> NeighbourAsync(Viewer viewer, Guid assetId, bool previous, CancellationToken cancellationToken)
    {
        var asset = await library.GetAsync(new MediaAssetId(assetId), cancellationToken);
        if (asset is null || !await access.CanSeeWorkAsync(viewer, asset.Asset.WorkId, cancellationToken))
        {
            return null;
        }

        var workId = asset.Asset.WorkId;
        var unitIds = (asset.UnitIds ?? asset.Asset.UnitIds ?? []).Where(u => u != workId).ToList();
        if (unitIds.Count == 0 || await catalog.GetByIdAsync(new WorkId(workId), cancellationToken) is not { Kind: WorkKind.Series })
        {
            return null; // a film has nothing after it, or before it
        }

        var all = await series.GetAllEpisodesAsync(new WorkId(workId), cancellationToken);
        var current = all.FirstOrDefault(e => unitIds.Contains(e.Id.Value));
        if (current is null)
        {
            return null;
        }

        // Specials only follow specials, and a numbered season never runs on into them.
        var special = current.SeasonNumber == SpecialsSeasonNumber;
        var ordered = Ordered(all.Where(e => (e.SeasonNumber == SpecialsSeasonNumber) == special));
        var assetByUnit = await AssetByUnitAsync(ordered, cancellationToken);
        var progressByAsset = (await OwnProgressAsync(viewer.UserId, [.. assetByUnit.Values], cancellationToken))
            .Select(ToView).ToDictionary(p => p.AssetId);

        var choice = previous
            ? NextEpisodes.Before(ordered, assetByUnit, assetId, unitIds, progressByAsset)
            : NextEpisodes.After(ordered, assetByUnit, assetId, unitIds, progressByAsset);
        return choice is null ? null : ToNextUp(workId, choice);
    }

    public async Task<IReadOnlyList<ContinueWatchingView>> GetContinueWatchingAsync(
        Viewer viewer, int limit, CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, MaxContinue);
        var rows = await dbContext.Progress
            .AsNoTracking()
            .Where(p => p.UserId == viewer.UserId && p.WorkId != null
                && (p.Played || (p.PositionTicks > 0 && (p.DurationTicks > 0 || p.PositionTicks >= ResumeFloorTicks))))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(InProgressScan)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var visible = await access.FilterWorksAsync(viewer, rows.Select(r => r.WorkId!.Value).Distinct().ToList(), cancellationToken);
        var workIds = rows.Select(r => r.WorkId!.Value).Where(visible.Contains).Distinct().Take(take).ToList();
        if (workIds.Count == 0)
        {
            return [];
        }

        var works = (await catalog.GetCardsAsync(workIds, cancellationToken)).ToDictionary(w => w.Id.Value);
        var latest = rows.GroupBy(r => r.WorkId!.Value).ToDictionary(g => g.Key, g => g.First());
        var items = new List<ContinueWatchingView>();

        // Films need nothing more than their row. Series need their episodes: one catalog read each, and one
        // read of Library and of the progress rows for all of them together — never one per row.
        var seriesIds = new List<Guid>();
        foreach (var id in workIds)
        {
            if (!works.TryGetValue(id, out var work))
            {
                continue;
            }

            if (work.Kind == WorkKind.Series)
            {
                seriesIds.Add(id);
            }
            else if (latest[id] is { Resumable: true } film)
            {
                items.Add(new ContinueWatchingView(
                    id, film.AssetId, film.UnitId ?? id, null, null, null, film.PositionTicks, film.DurationTicks, false, film.UpdatedAt,
                    ToTile(work)));
            }
        }

        if (seriesIds.Count > 0)
        {
            items.AddRange(await ContinueSeriesAsync(viewer.UserId, seriesIds, works, cancellationToken));
        }

        return items.OrderByDescending(i => i.UpdatedAt).ToList();
    }

    private static ContinueWatchingWork ToTile(WorkCard work) =>
        new(work.Kind.ToString(), work.Title, work.PosterSmallUrl, work.BackdropSmallUrl);

    private async Task<List<ContinueWatchingView>> ContinueSeriesAsync(
        Guid userId, IReadOnlyList<Guid> seriesIds, Dictionary<Guid, WorkCard> works, CancellationToken cancellationToken)
    {
        var orderedBySeries = new Dictionary<Guid, IReadOnlyList<EpisodeSummary>>();
        var specialsBySeries = new Dictionary<Guid, IReadOnlyList<EpisodeSummary>>();
        foreach (var id in seriesIds)
        {
            var episodes = await series.GetAllEpisodesAsync(new WorkId(id), cancellationToken);
            orderedBySeries[id] = Ordered(episodes.Where(e => e.SeasonNumber != SpecialsSeasonNumber));
            specialsBySeries[id] = Ordered(episodes.Where(e => e.SeasonNumber == SpecialsSeasonNumber));
        }

        var assetByUnit = await AssetByUnitAsync(
            [.. orderedBySeries.Values.Concat(specialsBySeries.Values).SelectMany(e => e)], cancellationToken);
        var progress = (await dbContext.Progress.AsNoTracking()
                .Where(p => p.UserId == userId && p.WorkId != null && seriesIds.Contains(p.WorkId.Value))
                .ToListAsync(cancellationToken))
            .Select(ToView)
            .ToDictionary(p => p.AssetId);

        var items = new List<ContinueWatchingView>();
        foreach (var (id, ordered) in orderedBySeries)
        {
            var choice = NextEpisodes.NextUp(ordered, assetByUnit, progress);
            DateTimeOffset? at = choice is { Anchored: true } ? choice.AnchorAt : null;

            // A special left half-watched is offered to resume — never as "next", which specials do not feed —
            // when it is the viewer's latest place in the series.
            var special = NextEpisodes.NextUp(specialsBySeries[id], assetByUnit, progress);
            if (special is { Anchored: true, IsNextUp: false, ResumePositionTicks: > 0, AnchorAt: { } specialAt }
                && (at is null || specialAt > at))
            {
                choice = special;
                at = specialAt;
            }

            if (choice is null || at is not { } lastAt)
            {
                continue; // only specials finished, or nothing left to watch
            }

            progress.TryGetValue(choice.AssetId, out var row);
            items.Add(new ContinueWatchingView(
                id, choice.AssetId, choice.Episode.Id.Value, choice.Episode.SeasonNumber, choice.Episode.Number,
                choice.Episode.Title, choice.ResumePositionTicks, row?.DurationTicks ?? 0, choice.IsNextUp, lastAt,
                ToTile(works[id])));
        }

        return items;
    }

    public async Task<HistoryPage> GetHistoryAsync(Viewer viewer, int limit, string? cursor, CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, MaxHistoryPage);
        var query = dbContext.Progress.AsNoTracking()
            .Where(p => p.UserId == viewer.UserId && p.WorkId != null && (p.Played || p.PlayCount > 0 || p.PositionTicks > 0));
        if (TryParseCursor(cursor, out var at, out var assetId))
        {
            query = query.Where(p => p.UpdatedAt < at || (p.UpdatedAt == at && p.AssetId.CompareTo(assetId) < 0));
        }

        // Read past the page: rows for titles the viewer lost access to are dropped after the read.
        var scan = Math.Min(take * 3, 100);
        var rows = await query.OrderByDescending(p => p.UpdatedAt).ThenByDescending(p => p.AssetId)
            .Take(scan + 1).ToListAsync(cancellationToken);
        var more = rows.Count > scan;
        rows = [.. rows.Take(scan)];

        var visible = rows.Count == 0
            ? new HashSet<Guid>()
            : [.. await access.FilterWorksAsync(viewer, rows.Select(r => r.WorkId!.Value).Distinct().ToList(), cancellationToken)];
        var page = rows.Where(r => visible.Contains(r.WorkId!.Value)).Take(take).ToList();
        var last = page.Count == take ? page[^1] : more && rows.Count > 0 ? rows[^1] : null;
        var next = last is not null && (more || rows.Where(r => visible.Contains(r.WorkId!.Value)).Skip(take).Any())
            ? $"{last.UpdatedAt.UtcTicks}.{last.AssetId:N}"
            : null;

        var episodesByWork = new Dictionary<Guid, Dictionary<Guid, EpisodeSummary>>();
        foreach (var work in page.Where(r => r.UnitId is { } u && u != r.WorkId).Select(r => r.WorkId!.Value).Distinct())
        {
            episodesByWork[work] = (await series.GetAllEpisodesAsync(new WorkId(work), cancellationToken))
                .ToDictionary(e => e.Id.Value);
        }

        var entries = page.Select(r =>
        {
            EpisodeSummary? episode = null;
            if (r.UnitId is { } unit && episodesByWork.TryGetValue(r.WorkId!.Value, out var map))
            {
                map.TryGetValue(unit, out episode);
            }

            return new HistoryEntryView(
                r.AssetId, r.WorkId!.Value, r.UnitId, episode?.SeasonNumber, episode?.Number, episode?.Title,
                r.Played, r.Resumable, r.PositionTicks, r.DurationTicks, r.PlayCount, r.UpdatedAt);
        }).ToList();
        return new HistoryPage(entries, next);
    }

    private static bool TryParseCursor(string? cursor, out DateTimeOffset at, out Guid assetId)
    {
        at = default;
        assetId = default;
        var parts = cursor?.Split('.');
        if (parts is not [var ticks, var id]
            || !long.TryParse(ticks, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var t)
            || t < 0 || t > DateTimeOffset.MaxValue.UtcTicks
            || !Guid.TryParseExact(id, "N", out assetId))
        {
            return false;
        }

        at = new DateTimeOffset(t, TimeSpan.Zero);
        return true;
    }

    public async Task<IReadOnlyList<WorkWatchState>> GetWatchStatesAsync(
        Viewer viewer, IReadOnlyList<Guid> workIds, CancellationToken cancellationToken = default)
    {
        var wanted = workIds.Distinct().Take(PlaybackService.MaxAssetsPerRequest).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var rows = await dbContext.Progress.AsNoTracking()
            .Where(p => p.UserId == viewer.UserId && p.WorkId != null && wanted.Contains(p.WorkId.Value))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var visible = await access.FilterWorksAsync(viewer, rows.Select(r => r.WorkId!.Value).Distinct().ToList(), cancellationToken);
        return rows
            .Where(r => visible.Contains(r.WorkId!.Value))
            .GroupBy(r => r.WorkId!.Value)
            .Select(g => g.OrderByDescending(r => r.UpdatedAt).First())
            .Select(r => new WorkWatchState(r.WorkId!.Value, r.AssetId, r.Played, r.Resumable, r.PositionTicks, r.DurationTicks))
            .ToList();
    }

    public async Task<PlaybackSettingsView> GetSettingsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.ViewerSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
        return row is null
            ? new PlaybackSettingsView(null, SubtitleMode.Forced, null, AutoplayNext: true, Saved: false)
            : new PlaybackSettingsView(row.AudioLanguage, row.SubtitleMode, row.SubtitleLanguage, row.AutoplayNext);
    }

    private static List<EpisodeSummary> Ordered(IEnumerable<EpisodeSummary> episodes) =>
        [.. episodes.OrderBy(e => e.SeasonNumber).ThenBy(e => e.Number)];

    private static NextUpView ToNextUp(Guid workId, NextEpisodes.Choice choice) => new(
        workId, choice.Episode.Id.Value, choice.AssetId, choice.Episode.SeasonNumber, choice.Episode.Number,
        choice.Episode.Title, choice.ResumePositionTicks);

    private async Task<Dictionary<Guid, Guid>> AssetByUnitAsync(
        IReadOnlyList<EpisodeSummary> episodes,
        CancellationToken cancellationToken)
    {
        var unitIds = episodes.Select(e => e.Id.Value).ToList();
        var assets = await library.GetByUnitsAsync(unitIds, cancellationToken);

        var wanted = unitIds.ToHashSet();
        var assetByUnit = new Dictionary<Guid, Guid>();
        foreach (var asset in assets)
        {
            if (asset.State != MediaAssetState.Active)
            {
                continue; // an upgraded-away or missing file does not play
            }

            foreach (var unitId in asset.UnitIds ?? [])
            {
                // Newest asset first (Library orders by CreatedAt desc), so the first one wins.
                if (wanted.Contains(unitId))
                {
                    assetByUnit.TryAdd(unitId, asset.Id.Value);
                }
            }
        }

        return assetByUnit;
    }

    internal static PlaybackProgressView ToView(PlaybackProgress progress) => new(
        progress.AssetId,
        progress.PositionTicks,
        progress.Played,
        progress.PlayCount,
        progress.UnitId,
        progress.DurationTicks,
        progress.WorkId,
        progress.UpdatedAt,
        progress.Resumable,
        progress.FinishedAt);
}
