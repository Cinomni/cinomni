using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Playback.Messaging;

namespace Cinomni.Playback.EventHandlers;

/// <summary>
/// Reacts to <see cref="AccountAccessRevoked"/> by asking for the account's playback to end. Enqueues a
/// command, as an event handler must: this one runs inside the relay's transaction. Keyed by the event,
/// so a redelivery is the same command.
/// </summary>
public sealed class AccountAccessRevokedHandler(ICommandQueue commandQueue) : IEventHandler<AccountAccessRevoked>
{
    public async Task HandleAsync(AccountAccessRevoked domainEvent, CancellationToken cancellationToken = default) =>
        await commandQueue.EnqueueAsync(
            new EndAccountSessionsCommand(domainEvent.UserId),
            idempotencyKey: $"end-account-sessions:{domainEvent.EventId}",
            cancellationToken);
}
