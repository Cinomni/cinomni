using Cinomni.Discovery.Contracts;
using Cinomni.Discovery.Indexers;
using Cinomni.Search.Contracts;

namespace Cinomni.E2E.Host;

/// <summary>
/// The indexer of the test host. It answers a search with the scripted releases whose title matches the
/// criterion (and whose season and episode match, when the criterion carries them), so the real
/// decision engine sees what a real indexer would have offered. <see cref="IndexerSwitch"/> makes it wait until
/// the caller gives up, the way an unresponsive indexer does.
/// </summary>
internal sealed class FakeIndexerClient(IndexerSwitch indexerSwitch) : IIndexerClient
{
    public async Task<IReadOnlyList<ReleaseCandidate>> SearchAsync(
        IndexerSummary indexer,
        IndexerCredential? credential,
        string? definitionContent,
        SearchCriterion criterion,
        CancellationToken cancellationToken = default)
    {
        if (indexerSwitch.Stalled)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        var term = criterion.Term.Trim();
        return World.Offers
            .Select(o => o.Candidate with { IndexerName = indexer.Name })
            .Where(c => Matches(c, term, criterion))
            .ToList();
    }

    private static bool Matches(ReleaseCandidate candidate, string term, SearchCriterion criterion)
    {
        var dotted = candidate.Title.Replace('.', ' ');
        if (!dotted.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return criterion.SeasonNumber is null
            || (candidate.SeasonNumber == criterion.SeasonNumber
                && (criterion.EpisodeNumber is null || candidate.EpisodeNumber == criterion.EpisodeNumber));
    }
}

/// <summary>Whether the indexer fake answers or hangs.</summary>
internal sealed class IndexerSwitch
{
    private volatile bool _stalled;

    public bool Stalled => _stalled;

    public void Set(bool stalled) => _stalled = stalled;
}
