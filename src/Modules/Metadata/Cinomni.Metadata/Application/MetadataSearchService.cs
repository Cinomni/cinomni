using Cinomni.Kernel.Results;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;
using Microsoft.Extensions.Logging;

namespace Cinomni.Metadata.Application;

/// <summary>
/// Searches the configured providers for content by term (behind the ACL) and returns neutral candidates
/// tagged with their origin provider. Only providers that support the requested media kind <i>and are
/// available</i> are queried, consulted in configured priority order; a provider that fails is skipped,
/// not fatal. A live query — nothing is persisted until a work is refreshed.
/// <para>
/// Availability is what separates an empty answer from no answer. A provider with no API key is not a
/// provider that found nothing; it is one that was never asked. When the requested kind has no available
/// provider left the search fails with <see cref="MetadataErrors.NoProvider"/> rather than succeeding
/// with an empty list, so the client can say "no provider is configured" instead of "no titles matched".
/// </para>
/// <para>
/// Candidates are then de-duplicated across providers (<see cref="MetadataCandidateMerge"/>): because the
/// providers are consulted in priority order, the highest-priority row survives a merge and inherits the
/// external ids the duplicates contributed. Without this a series search returns the same show once per
/// provider.
/// </para>
/// </summary>
public sealed class MetadataSearchService(
    IEnumerable<IMetadataSource> sources,
    MetadataOptions options,
    ILogger<MetadataSearchService> logger) : IMetadataSearch, IMetadataIdentification
{
    public async Task<Result<IReadOnlyList<MetadataCandidate>>> SearchAsync(
        string term,
        int? year,
        MetadataMediaKind kind = MetadataMediaKind.Movie,
        CancellationToken cancellationToken = default)
    {
        var (ordered, unavailable) = ProvidersOf(kind);

        // Nobody to ask is not a miss. Returning an empty list here is what let a movie search on an
        // installation with no TMDB key read as "no titles matched" — the provider that would have
        // answered has already named its configuration key in the log, once, and the caller now gets a
        // failure it can present as such instead of an absence.
        if (ordered.Count == 0)
        {
            return Result<IReadOnlyList<MetadataCandidate>>.Failure(
                MetadataErrors.NoProviderAvailable(kind, unavailable.Select(s => s.Name).ToList()));
        }

        var (candidates, silent) = await AskAsync(ordered, term, year, kind, cancellationToken);

        // Nothing found by providers that did not all answer is not "no such title": the one that did not
        // answer may have had it. Said with the names, so the person knows whose answer is missing. A
        // search that found something is not turned into a failure by a provider that stayed quiet.
        return candidates.Count == 0 && silent.Count > 0
            ? Result<IReadOnlyList<MetadataCandidate>>.Failure(MetadataErrors.ProvidersDidNotAnswer(kind, silent))
            : Result<IReadOnlyList<MetadataCandidate>>.Success(candidates);
    }

    async Task<MetadataAnswer> IMetadataIdentification.SearchAsync(
        string term,
        int? year,
        MetadataMediaKind kind,
        CancellationToken cancellationToken)
    {
        var (ordered, _) = ProvidersOf(kind);
        if (ordered.Count == 0)
        {
            return new MetadataAnswer(MetadataAnswerStatus.NoProvider, []);
        }

        var (candidates, silent) = await AskAsync(ordered, term, year, kind, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new MetadataAnswer(
            silent.Count == 0 ? MetadataAnswerStatus.Answered : MetadataAnswerStatus.Unavailable, candidates);
    }

    public async Task<MetadataAnswer> FindByIdAsync(
        string idProvider,
        string value,
        MetadataMediaKind kind,
        CancellationToken cancellationToken = default)
    {
        // Whoever numbers the title answers for it first; the others only know it by reference.
        var asked = ProvidersOf(kind).Ordered
            .Where(s => s.CanLookUp(idProvider, kind))
            .OrderByDescending(s => string.Equals(s.Name, idProvider, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (asked.Count == 0)
        {
            return new MetadataAnswer(MetadataAnswerStatus.NoProvider, []);
        }

        var everybodyAnswered = true;
        foreach (var source in asked)
        {
            var found = await source.LookupAsync(idProvider, value, kind, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (found is null)
            {
                everybodyAnswered = false;
                continue;
            }

            if (found.Count > 0)
            {
                return new MetadataAnswer(MetadataAnswerStatus.Answered, [ToContract(source.Name, kind, found[0])]);
            }
        }

        return new MetadataAnswer(
            everybodyAnswered ? MetadataAnswerStatus.Answered : MetadataAnswerStatus.Unavailable, []);
    }

    /// <summary>
    /// The providers of a kind in configured priority order. Whoever is skipped gets to say why, once for
    /// the process and naming its own configuration key: skipping silently is what made an unconfigured
    /// installation indistinguishable from an empty internet.
    /// </summary>
    private (List<IMetadataSource> Ordered, List<IMetadataSource> Unavailable) ProvidersOf(MetadataMediaKind kind)
    {
        var capable = sources
            .Where(s => s.SupportedKinds.Contains(kind))
            .OrderBy(s => options.PriorityOf(s.Name))
            .ToList();
        var unavailable = capable.Where(s => !s.IsAvailable).ToList();
        foreach (var source in unavailable)
        {
            source.AnnounceUnavailable();
        }

        return (capable.Where(s => s.IsAvailable).ToList(), unavailable);
    }

    private async Task<(IReadOnlyList<MetadataCandidate> Candidates, IReadOnlyList<string> Silent)> AskAsync(
        IReadOnlyList<IMetadataSource> ordered,
        string term,
        int? year,
        MetadataMediaKind kind,
        CancellationToken cancellationToken)
    {
        var query = new MetadataProviderQuery(term, year, kind);
        var results = new List<MetadataCandidate>();
        var silent = new List<string>();
        foreach (var source in ordered)
        {
            try
            {
                if (await source.TrySearchAsync(query, cancellationToken) is { } candidates)
                {
                    results.AddRange(candidates.Select(c => ToContract(source.Name, kind, c)));
                    continue;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Metadata provider {Provider} search failed.", source.Name);
            }

            silent.Add(source.Name);
        }

        // Sharing an external id proves two rows are the same work, so that merge is safe for any kind.
        // The title+year fallback is a heuristic and only runs for a series: that is where the pain is
        // (three providers, one show, three rows) and where an exact title+year collision between two
        // distinct works is least likely. A movie search keeps the behaviour it ships with today.
        return (
            MetadataCandidateMerge.Merge(results, mergeByTitleAndYear: kind == MetadataMediaKind.Series),
            silent);
    }

    private static MetadataCandidate ToContract(string provider, MetadataMediaKind kind, ProviderMetadataCandidate candidate)
    {
        var externalIds = candidate.ExternalIds ?? ProviderExternalIds.None;
        return new MetadataCandidate(
            provider,
            kind,
            candidate.ExternalId,
            candidate.Title,
            candidate.Year,
            candidate.Overview,
            externalIds.TvdbId,
            externalIds.ImdbId,
            externalIds.TmdbId,
            candidate.OriginalTitle,
            candidate.PosterUrl);
    }
}
