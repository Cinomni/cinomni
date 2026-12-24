using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;

namespace Cinomni.E2E.Host;

/// <summary>
/// The metadata providers of the test host. Two of them, under the names the production configuration
/// ranks (movies come from "tmdb", series from "tvdb"), so the priority and structure-claim rules the
/// real modules apply run unchanged. Both answer from <see cref="World"/> and can be switched off
/// together, which is how a journey makes a provider outage happen.
/// </summary>
internal sealed class FakeMetadataSource(string name, MetadataMediaKind kind, ProviderSwitch provider) : IMetadataSource
{
    public string Name => name;

    public IReadOnlySet<MetadataMediaKind> SupportedKinds { get; } = new HashSet<MetadataMediaKind> { kind };

    public Task<IReadOnlyList<ProviderMetadataCandidate>> SearchAsync(
        MetadataProviderQuery query,
        CancellationToken cancellationToken = default)
    {
        provider.ThrowIfDown();
        var hits = World.Titles
            .Where(t => t.IsSeries == (kind == MetadataMediaKind.Series))
            .Where(t => t.Name.Contains(query.Term.Trim(), StringComparison.OrdinalIgnoreCase)
                        && (query.Year is null || query.Year == t.Year))
            .Select(t => new ProviderMetadataCandidate(t.ExternalId, t.Name, t.Year, "A synthetic title."))
            .ToList();
        return Task.FromResult<IReadOnlyList<ProviderMetadataCandidate>>(hits);
    }

    public bool CanLookUp(string idProvider, MetadataMediaKind requested) =>
        requested == kind && string.Equals(idProvider, name, StringComparison.OrdinalIgnoreCase);

    // Answers for an id the way a provider does: empty when it knows no such id, null when it cannot answer.
    public Task<IReadOnlyList<ProviderMetadataCandidate>?> LookupAsync(
        string idProvider,
        string value,
        MetadataMediaKind requested,
        CancellationToken cancellationToken = default)
    {
        provider.Count();
        if (provider.IsDown)
        {
            return Task.FromResult<IReadOnlyList<ProviderMetadataCandidate>?>(null);
        }

        var hits = World.Titles
            .Where(t => t.IsSeries == (kind == MetadataMediaKind.Series) && t.ExternalId == value)
            .Select(t => new ProviderMetadataCandidate(t.ExternalId, t.Name, t.Year, "A synthetic title."))
            .ToList();
        return Task.FromResult<IReadOnlyList<ProviderMetadataCandidate>?>(hits);
    }

    public Task<ProviderMetadataResult?> FetchAsync(
        string externalId,
        MetadataMediaKind requested,
        CancellationToken cancellationToken = default)
    {
        provider.ThrowIfDown();
        var title = World.Titles.FirstOrDefault(t => t.ExternalId == externalId && t.IsSeries == (kind == MetadataMediaKind.Series));
        return Task.FromResult<ProviderMetadataResult?>(title is null
            ? null
            : title.IsSeries ? World.SeriesResult() : World.MovieResult(title));
    }
}

/// <summary>Whether the fake provider answers. Shared by both sources and flipped by the control surface.</summary>
internal sealed class ProviderSwitch
{
    private volatile bool _down;

    private int _calls;

    public bool IsDown => _down;

    /// <summary>How many questions the providers were asked since the process began, answered or not.</summary>
    public int Calls => Volatile.Read(ref _calls);

    public void Set(bool down) => _down = down;

    public void Count() => Interlocked.Increment(ref _calls);

    public void ThrowIfDown()
    {
        Count();
        if (_down)
        {
            throw new HttpRequestException("The metadata provider is switched off by the test host.");
        }
    }
}

/// <summary>Trending lists are an outbound call to a real provider; the test host has none.</summary>
internal sealed class NoTrendingLists : IMetadataLists
{
    public Task<IReadOnlyList<TrendingTitle>> TrendingAsync(
        MetadataMediaKind kind,
        int limit,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TrendingTitle>>([]);
}
