using Cinomni.Kernel.Messaging;

namespace Cinomni.Discovery.Contracts;

/// <summary>Stable registered names of the Discovery integration events.</summary>
public static class DiscoveryEventNames
{
    public const string SearchCompleted = "discovery.search-completed";
    public const string IndexerDegraded = "discovery.indexer-degraded";
    public const string IndexerRecovered = "discovery.indexer-recovered";
}

/// <summary>
/// A federated search finished. Best-effort by design (event-catalog: a lost one is simply
/// re-driven by the next SearchRequested); it carries the execution id and count, not the
/// results — a consumer pulls those through <see cref="IReleaseSearchResults"/>. The optional
/// <paramref name="TargetId"/> correlates back to the monitored target that triggered it.
/// </summary>
/// <param name="NoIndexerAnswered">
/// Every indexer that could have been asked failed or was backing off, so the empty result says nothing
/// about the title. Trailing optional: an older payload means the search was answered.
/// </param>
public sealed record SearchCompleted(
    Guid SearchId, Guid? TargetId, int ResultCount, bool NoIndexerAnswered = false) : DomainEvent
{
    public override string IdempotencyKey => $"search-completed:{SearchId}";
}

/// <summary>
/// An indexer failed several searches in a row and is being left alone for a while. Consumed by
/// Notifications. Carries a bounded failure code and never the indexer's address, which holds its API key.
/// </summary>
/// <param name="Code">The stable name of the last failure.</param>
/// <param name="NextAttemptAt">When it is tried again by itself.</param>
public sealed record IndexerDegraded(
    Guid IndexerId, string Name, int ConsecutiveFailures, string Code, DateTimeOffset NextAttemptAt, DateTimeOffset At)
    : DomainEvent
{
    public override string IdempotencyKey => $"indexer-degraded:{IndexerId}:{At.UtcTicks}";
}

/// <summary>An indexer that was degraded answered again.</summary>
public sealed record IndexerRecovered(Guid IndexerId, string Name, DateTimeOffset At) : DomainEvent
{
    public override string IdempotencyKey => $"indexer-recovered:{IndexerId}:{At.UtcTicks}";
}
