using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Application;

/// <summary>One prepared copy as the operator's list shows it: no path, and nothing FFmpeg wrote.</summary>
public sealed record PreparedCopyView(
    Guid Id,
    Guid AssetId,
    string? Title,
    Guid VersionId,
    int? AudioStreamIndex,
    string State,
    string Reason,
    string? Failure,
    double DurationSeconds,
    double PreparedSeconds,
    double? Speed,
    double? RemainingSeconds,
    long? SizeBytes,
    DateTimeOffset RequestedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? LastPlayedAt);

/// <summary>The prepared copies, and the space they take against the operator's budget.</summary>
public sealed record PreparedCopyListView(bool Enabled, long SpaceBytes, long UsedBytes, IReadOnlyList<PreparedCopyView> Copies);

/// <summary>
/// The operator's list of prepared copies. Titles are read for the viewer asking, through the scoped
/// catalog twin, so the list never names a title that viewer may not see; Library is only asked which
/// work a file belongs to.
/// </summary>
public sealed class PreparedCopyReports(
    PlaybackDbContext dbContext,
    ILiveOptions<PreparedCopyOptions> settings,
    ILibraryQuery library,
    ICatalogBrowse catalog)
{
    public async Task<PreparedCopyListView> ListAsync(Viewer viewer, CancellationToken cancellationToken = default)
    {
        var copies = await dbContext.PreparedCopies.AsNoTracking()
            .Where(c => c.State != PreparedCopyState.Removed)
            .OrderBy(c => c.RequestedAt)
            .ToListAsync(cancellationToken);
        var queue = copies.Where(c => c.IsInProgress).ToList();
        var options = settings.Current;
        var titles = await TitlesAsync(viewer, copies.Select(c => c.AssetId).Distinct().ToList(), cancellationToken);

        return new PreparedCopyListView(
            options.Enabled,
            options.SpaceBytes,
            copies.Where(c => c.State == PreparedCopyState.Ready).Sum(c => c.SizeBytes ?? 0),
            [.. copies.Select(copy => new PreparedCopyView(
                copy.Id,
                copy.AssetId,
                titles.GetValueOrDefault(copy.AssetId),
                copy.VersionId,
                copy.AudioStreamIndex,
                copy.State.ToString(),
                copy.Reason,
                copy.Failure,
                copy.DurationSeconds,
                copy.PreparedSeconds,
                copy.Speed,
                copy.IsInProgress ? Math.Round(PreparedCopyEstimate.Progress(copy, queue).Remaining.TotalSeconds) : null,
                copy.SizeBytes,
                copy.RequestedAt,
                copy.CompletedAt,
                copy.LastPlayedAt))]);
    }

    /// <summary>
    /// The title each asset is a file of. A copy is bounded by the space budget, so there are few: one
    /// Library read and one Catalog read each.
    /// </summary>
    private async Task<Dictionary<Guid, string>> TitlesAsync(
        Viewer viewer, IReadOnlyList<Guid> assetIds, CancellationToken cancellationToken)
    {
        var titles = new Dictionary<Guid, string>();
        foreach (var assetId in assetIds)
        {
            if (await library.GetAsync(new MediaAssetId(assetId), cancellationToken) is not { } asset
                || await catalog.GetByIdAsync(viewer, new WorkId(asset.Asset.WorkId), cancellationToken) is not { } work)
            {
                continue;
            }

            titles[assetId] = work.Year is { } year ? $"{work.Title} ({year})" : work.Title;
        }

        return titles;
    }
}
