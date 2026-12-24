using Cinomni.Discovery.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Monitoring.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Monitoring.EventHandlers;

/// <summary>
/// Reacts to a search no indexer could answer: the sweep had stamped the target as searched, so without
/// this it would not be asked again for hours, as if the title had been looked for and not found.
/// </summary>
public sealed class UnansweredSearchHandler(ICommandQueue commandQueue) : IEventHandler<SearchCompleted>
{
    public async Task HandleAsync(SearchCompleted domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent is { NoIndexerAnswered: true, TargetId: { } targetId })
        {
            await commandQueue.EnqueueAsync(
                new LiftSearchCooldownCommand(targetId),
                idempotencyKey: $"lift-search-cooldown:{domainEvent.SearchId}",
                cancellationToken);
        }
    }
}
