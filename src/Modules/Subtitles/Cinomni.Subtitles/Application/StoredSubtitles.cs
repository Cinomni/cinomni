using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Cinomni.Subtitles.Contracts;
using Cinomni.Subtitles.Files;
using Cinomni.Subtitles.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Subtitles.Application;

/// <summary>
/// Makes the subtitles somebody already keeps beside a video playable. Their folder is only read: the
/// files stay as they are and where they are, and no synchronization runs on them, because its result
/// would have to be written beside them.
/// </summary>
public sealed class StoredSubtitles(
    SubtitlesDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    ILibraryQuery library,
    ISubtitleFileStore fileStore)
{
    /// <summary>What a stored subtitle says where a downloaded one names its provider.</summary>
    public const string Provider = "stored";

    /// <summary>More languages than this beside one video is not a household's collection.</summary>
    public const int MaxPerVideo = 20;

    public async Task RecordAsync(Guid assetId, CancellationToken cancellationToken = default)
    {
        var asset = await library.GetAsync(new MediaAssetId(assetId), cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id == asset.Asset.PrimaryVersionId);
        if (version is not { Origin: MediaFileOrigin.Adopted })
        {
            return;
        }

        // The library keeps one external track per language, so one file per language is recorded: the
        // complete one before the one for the hard of hearing, and a forced one only when it is all there is.
        var sidecars = fileStore.ListBeside(version.FullPath)
            .Select(path => StoredSidecar.Read(version.FullPath, path))
            .OfType<StoredSidecar>()
            .GroupBy(sidecar => sidecar.Language, StringComparer.Ordinal)
            .Select(group => group
                .OrderBy(sidecar => sidecar.Forced)
                .ThenBy(sidecar => sidecar.HearingImpaired)
                .ThenBy(sidecar => sidecar.Path, StringComparer.Ordinal)
                .First())
            .OrderBy(sidecar => sidecar.Language, StringComparer.Ordinal)
            .Take(MaxPerVideo)
            .ToList();
        if (sidecars.Count == 0)
        {
            return;
        }

        var known = await dbContext.Assets
            .Where(subtitle => subtitle.AssetId == assetId)
            .Select(subtitle => subtitle.Language)
            .ToListAsync(cancellationToken);
        var searches = await dbContext.Searches
            .Where(search => search.AssetId == assetId)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var added = new List<(SubtitleSearch Search, bool IsNew, SubtitleAsset Subtitle)>();
        foreach (var sidecar in sidecars.Where(sidecar => !known.Contains(sidecar.Language, StringComparer.OrdinalIgnoreCase)))
        {
            var existing = searches.FirstOrDefault(search => search.Language == sidecar.Language
                && search.Forced == sidecar.Forced && search.HearingImpaired == sidecar.HearingImpaired);
            if (existing is not null and not { State: SubtitleSearchState.Requested or SubtitleSearchState.NotFound })
            {
                continue;
            }

            var search = existing
                ?? SubtitleSearch.Create(assetId, sidecar.Language, sidecar.Forced, sidecar.HearingImpaired, now);
            var subtitle = SubtitleAsset.Create(
                assetId, search.Id, sidecar.Language, sidecar.Forced, sidecar.HearingImpaired,
                sidecar.Format, sidecar.Path, Provider, score: 0, now);
            search.MarkStored(subtitle.Id, now);
            added.Add((search, existing is null, subtitle));
        }

        if (added.Count == 0)
        {
            return;
        }

        await unitOfWork.ExecuteAsync(async token =>
        {
            foreach (var (search, isNew, subtitle) in added)
            {
                if (isNew)
                {
                    dbContext.Searches.Add(search);
                }

                dbContext.Assets.Add(subtitle);
            }

            await dbContext.SaveChangesAsync(token);
            foreach (var (_, _, subtitle) in added)
            {
                await eventBus.PublishAsync(
                    new SubtitleAvailable(
                        subtitle.Id, assetId, subtitle.Language, subtitle.Forced, subtitle.HearingImpaired, subtitle.Path),
                    token);
            }
        }, cancellationToken);
    }
}
