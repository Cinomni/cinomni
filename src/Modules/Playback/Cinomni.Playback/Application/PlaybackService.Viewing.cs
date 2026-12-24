using System.Data.Common;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>What a viewer keeps between titles: watched state, track choices by language, settings.</summary>
public sealed partial class PlaybackService
{
    /// <summary>The most files one watched/unwatched or history request may name — a season, generously.</summary>
    public const int MaxAssetsPerRequest = 200;

    private static string SourceMissingMessage(Viewer viewer) => viewer.IsAdministrator
        ? "The file for this title is not on the server. Check that the library folder is mounted and the file is still there, then scan the library."
        : "This title is not available right now. Ask the person who runs the server to check it.";

    /// <summary>A file that serves an episode rather than a film: its units are not the work itself.</summary>
    private static bool IsSeriesFile(MediaAssetDetail asset) =>
        (asset.UnitIds ?? asset.Asset.UnitIds)?.Any(u => u != asset.Asset.WorkId) == true;

    /// <summary>
    /// What the viewer wants by language: the last choice made on this series, then their saved defaults.
    /// Never fails the session: a row that cannot be read costs the preference, not the film.
    /// </summary>
    private async Task<TrackDefaults> ReadDefaultsAsync(Guid userId, Guid? seriesId, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await dbContext.ViewerSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
            var choice = seriesId is { } work
                ? await dbContext.WorkChoices.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.UserId == userId && x.WorkId == work, cancellationToken)
                : null;
            var seriesSubtitles = choice?.SubtitlesOn switch
            {
                false => new SubtitleWant(SubtitleMode.Off, null),
                true => new SubtitleWant(SubtitleMode.Always, choice.SubtitleLanguage, choice.SubtitleForced),
                _ => null,
            };
            return new TrackDefaults(
                choice?.AudioLanguage,
                settings?.AudioLanguage,
                seriesSubtitles,
                settings is null ? null : new SubtitleWant(settings.SubtitleMode, settings.SubtitleLanguage));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not read the playback defaults of a viewer; the file's own apply.");
            return new TrackDefaults(null, null, null, null);
        }
    }

    /// <summary>
    /// Keeps what the viewer picked themselves — an audio track, subtitles on a track or off — on the file
    /// (by stream, as before) and on the series (by language, so the next episode follows). Best effort: a
    /// failure here never stops a session.
    /// </summary>
    private async Task RememberExplicitChoicesAsync(
        Guid userId,
        MediaAssetDetail asset,
        MediaVersionSummary version,
        bool isSeries,
        PlaybackPreferences? preferences,
        int? audioIndex,
        int? subtitleIndex,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // What a reopen carries over to keep playing the same way is not a choice: only a viewer's pick is.
        var audioChosen = preferences?.AudioStreamIndex is not null && preferences.KeepAudio == false;
        var subtitleChosen = (preferences is { SubtitlesOff: true } || preferences?.SubtitleStreamIndex is not null)
            && preferences.KeepSubtitles == false;
        if (!audioChosen && !subtitleChosen)
        {
            return;
        }

        try
        {
            dbContext.ChangeTracker.Clear();
            var workId = asset.Asset.WorkId;
            var progress = await dbContext.Progress.FirstOrDefaultAsync(
                p => p.UserId == userId && p.AssetId == asset.Asset.Id.Value, cancellationToken);
            if (progress is null)
            {
                progress = PlaybackProgress.Create(userId, asset.Asset.Id.Value, now);
                progress.Correlate(workId, (asset.UnitIds ?? asset.Asset.UnitIds)?.FirstOrDefault());
                dbContext.Progress.Add(progress);
            }

            var choice = isSeries
                ? await dbContext.WorkChoices.FirstOrDefaultAsync(c => c.UserId == userId && c.WorkId == workId, cancellationToken)
                : null;
            if (isSeries && choice is null)
            {
                choice = WorkTrackChoice.Create(userId, workId, now);
                dbContext.WorkChoices.Add(choice);
            }

            if (audioChosen && audioIndex is { } audio)
            {
                progress.RememberAudio(audio);
                var language = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.StreamIndex == audio)?.Language;
                if (choice is not null && LanguageCodes.Primary(language) is { } audioLanguage)
                {
                    choice.ChooseAudio(audioLanguage, now);
                }
            }

            if (subtitleChosen)
            {
                progress.RememberSubtitle(subtitleIndex);
                if (subtitleIndex is null)
                {
                    choice?.ChooseSubtitlesOff(now);
                }
                else
                {
                    var track = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.StreamIndex == subtitleIndex);
                    if (choice is not null && LanguageCodes.Primary(track?.Language) is { } subtitleLanguage)
                    {
                        choice.ChooseSubtitles(subtitleLanguage, track!.IsForced, now);
                    }
                }
            }

            await unitOfWork.ExecuteAsync(token => dbContext.SaveChangesAsync(token), cancellationToken);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not remember a track choice for asset {AssetId}.", asset.Asset.Id.Value);
        }
        finally
        {
            dbContext.ChangeTracker.Clear();
        }
    }

    public async Task<IReadOnlyList<PlaybackProgressView>> SetPlayedAsync(
        Viewer viewer,
        IReadOnlyList<Guid> assetIds,
        bool played,
        CancellationToken cancellationToken = default)
    {
        var wanted = assetIds.Distinct().Take(MaxAssetsPerRequest).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        // Which of these files the viewer may know about: the same reply for hidden and absent.
        var assets = new Dictionary<Guid, MediaAssetDetail>();
        foreach (var id in wanted)
        {
            if (await library.GetAsync(new MediaAssetId(id), cancellationToken) is { } asset)
            {
                assets[id] = asset;
            }
        }

        var visibleWorks = await access.FilterWorksAsync(
            viewer, assets.Values.Select(a => a.Asset.WorkId).Distinct().ToList(), cancellationToken);
        var allowed = assets.Where(a => visibleWorks.Contains(a.Value.Asset.WorkId)).ToList();
        if (allowed.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var ids = allowed.Select(a => a.Key).ToList();
        for (var attempt = 1; ; attempt++)
        {
            dbContext.ChangeTracker.Clear();
            var rows = await dbContext.Progress.Where(p => p.UserId == viewer.UserId && ids.Contains(p.AssetId))
                .ToDictionaryAsync(p => p.AssetId, cancellationToken);
            var views = new List<PlaybackProgressView>();
            foreach (var (assetId, asset) in allowed)
            {
                if (!rows.TryGetValue(assetId, out var row))
                {
                    if (!played)
                    {
                        // Nothing to forget, and still an answer: saying "unwatched" twice, or of a title never
                        // started, is the same as saying it once.
                        views.Add(new PlaybackProgressView(
                            assetId, 0, false, 0, (asset.UnitIds ?? asset.Asset.UnitIds)?.FirstOrDefault(),
                            WorkId: asset.Asset.WorkId));
                        continue;
                    }

                    row = PlaybackProgress.Create(viewer.UserId, assetId, now);
                    row.Correlate(asset.Asset.WorkId, (asset.UnitIds ?? asset.Asset.UnitIds)?.FirstOrDefault());
                    dbContext.Progress.Add(row);
                    rows[assetId] = row;
                }

                await CorrelateAsync(row, assetId, cancellationToken);
                row.SetPlayed(played, now);
            }

            try
            {
                await unitOfWork.ExecuteAsync(token => dbContext.SaveChangesAsync(token), cancellationToken);
                views.AddRange(rows.Values.Select(PlaybackQuery.ToView));
                return views;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                // A first mark of the same title raced this one for the row: read it again and apply on top.
            }
            finally
            {
                dbContext.ChangeTracker.Clear();
            }
        }
    }

    public async Task RemoveFromHistoryAsync(Guid userId, IReadOnlyList<Guid> assetIds, CancellationToken cancellationToken = default)
    {
        var wanted = assetIds.Distinct().Take(MaxAssetsPerRequest).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(
            token => dbContext.Progress.Where(p => p.UserId == userId && wanted.Contains(p.AssetId)).ExecuteDeleteAsync(token),
            cancellationToken);
    }

    public async Task<Result> SaveSettingsAsync(Guid userId, PlaybackSettingsView settings, CancellationToken cancellationToken = default)
    {
        var audio = string.IsNullOrWhiteSpace(settings.AudioLanguage) ? null : settings.AudioLanguage.Trim();
        var subtitle = string.IsNullOrWhiteSpace(settings.SubtitleLanguage) ? null : settings.SubtitleLanguage.Trim();
        if ((audio is not null && !LanguageCodes.IsValid(audio)) || (subtitle is not null && !LanguageCodes.IsValid(subtitle))
            || !Enum.IsDefined(settings.SubtitleMode))
        {
            return Result.Failure(new Error(PlaybackErrors.InvalidSetting, "Choose a language from the list."));
        }

        var now = DateTimeOffset.UtcNow;
        for (var attempt = 1; ; attempt++)
        {
            dbContext.ChangeTracker.Clear();
            var row = await dbContext.ViewerSettings.FirstOrDefaultAsync(x => x.UserId == userId, cancellationToken);
            if (row is null)
            {
                row = ViewerPlaybackSettings.Create(userId, now);
                dbContext.ViewerSettings.Add(row);
            }

            row.Apply(audio, settings.SubtitleMode, subtitle, settings.AutoplayNext, now);
            try
            {
                await unitOfWork.ExecuteAsync(token => dbContext.SaveChangesAsync(token), cancellationToken);
                return Result.Success();
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                // Two saves of a first row at once: the second finds the first and updates it.
            }
            finally
            {
                dbContext.ChangeTracker.Clear();
            }
        }
    }
}
