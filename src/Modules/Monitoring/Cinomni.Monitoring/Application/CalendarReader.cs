using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Security;
using Cinomni.Monitoring.Contracts;

namespace Cinomni.Monitoring.Application;

/// <summary>One airing the calendar shows. The work's title and poster come from Catalog; Monitoring does not store them.</summary>
public sealed record CalendarEntry(
    Guid TargetId,
    Guid WorkId,
    string WorkTitle,
    TargetKind Kind,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? EpisodeTitle,
    DateOnly AirDate,
    DateTimeOffset? AirsAt,
    bool Monitored,
    bool IsMissing,
    string? PosterSmallUrl = null);

/// <summary>
/// The calendar as one person sees it. Monitoring owns the dates; Catalog owns which works that person
/// may see and what those works are called. A hidden work is absent, not marked — the same rule as the
/// wanted list.
/// </summary>
public sealed class CalendarReader(IMonitoringQuery query, IContentAccess access, ICatalogQuery catalog)
{
    /// <summary>
    /// How many raw pages a member's calendar reads to fill one page of what they may see. Bounded, so a
    /// window full of hidden titles costs a few reads rather than the whole table.
    /// </summary>
    private const int MaxPagesPerRead = 5;

    /// <summary>
    /// The first of those pages when a caller wants only a few airings. Usually it holds them; when it does not,
    /// the pages after it are full ones, so a few are found wherever a whole page would have found them.
    /// </summary>
    private const int FirstPageOfAFew = 100;

    /// <param name="viewer">Who is asking.</param>
    /// <param name="from">The first day.</param>
    /// <param name="to">The last day.</param>
    /// <param name="limit">How many airings to answer at most, the soonest first.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<IReadOnlyList<CalendarEntry>> ListAsync(
        Viewer viewer,
        DateOnly from,
        DateOnly to,
        int limit = MonitoringPaging.MaxPageSize,
        CancellationToken cancellationToken = default)
    {
        var airing = await VisibleAiringAsync(viewer, from, to, limit, cancellationToken);
        var works = await WorksAsync(airing, cancellationToken);
        return airing.Select(target => ToEntry(target, works)).ToList();
    }

    /// <summary>
    /// Up to <paramref name="limit"/> airings the viewer may see. Filtered page by page rather than after one
    /// capped read: cutting at the page size first and filtering second showed a member fewer rows than there
    /// were, with nothing to say so — the client only warns when the page comes back full.
    /// </summary>
    private async Task<List<MonitoredTargetSummary>> VisibleAiringAsync(
        Viewer viewer, DateOnly from, DateOnly to, int limit, CancellationToken cancellationToken)
    {
        if (viewer.IsAdministrator)
        {
            return [.. await query.ListAiringAsync(from, to, limit, 0, cancellationToken)];
        }

        var result = new List<MonitoredTargetSummary>();
        var pageSize = limit <= FirstPageOfAFew ? FirstPageOfAFew : MonitoringPaging.MaxPageSize;
        var offset = 0;
        var pages = pageSize == MonitoringPaging.MaxPageSize ? MaxPagesPerRead : MaxPagesPerRead + 1;
        for (var page = 0; page < pages && result.Count < limit; page++)
        {
            var raw = await query.ListAiringAsync(from, to, pageSize, offset, cancellationToken);

            if (raw.Count > 0)
            {
                var visible = await access.FilterWorksAsync(
                    viewer, raw.Select(t => t.WorkId.Value).Distinct().ToList(), cancellationToken);
                result.AddRange(raw.Where(t => visible.Contains(t.WorkId.Value)));
            }

            if (raw.Count < pageSize)
            {
                break;
            }

            offset += pageSize;
            pageSize = MonitoringPaging.MaxPageSize;
        }

        return result.Count > limit ? result[..limit] : result;
    }

    /// <summary>Every work on the page in one read of Catalog, not one per work.</summary>
    private async Task<Dictionary<Guid, WorkCard>> WorksAsync(
        IReadOnlyList<MonitoredTargetSummary> airing,
        CancellationToken cancellationToken)
    {
        var ids = airing.Select(t => t.WorkId.Value).Distinct().ToList();
        var works = await catalog.GetCardsAsync(ids, cancellationToken);
        return works.ToDictionary(work => work.Id.Value);
    }

    private static CalendarEntry ToEntry(MonitoredTargetSummary target, Dictionary<Guid, WorkCard> works)
    {
        var published = target.PublishedAirDate
            ?? (target.AirDate is { } airsAt ? DateOnly.FromDateTime(airsAt.UtcDateTime) : DateOnly.MinValue);
        works.TryGetValue(target.WorkId.Value, out var work);
        return new CalendarEntry(
            target.Id.Value,
            target.WorkId.Value,
            string.IsNullOrWhiteSpace(work?.Title) ? target.Title ?? "Untitled" : work.Title,
            target.Kind,
            target.SeasonNumber,
            target.EpisodeNumber,
            target.Title,
            published,
            target.AirDate,
            target.Monitored,
            target.IsMissing,
            work?.PosterSmallUrl);
    }
}
