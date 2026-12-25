using Cinomni.Kernel.Messaging;
using Cinomni.Notifications.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Requests.Contracts;

namespace Cinomni.Notifications.EventHandlers;

/// <summary>
/// Tells the account that asked how its request came out, in its own inbox and nowhere else. An approval
/// the requester gave themselves (a trusted account's request is approved on submission) is not news and
/// raises nothing. Enqueues a command, as an event handler must; idempotent by request.
/// </summary>
public sealed class MediaRequestApprovedHandler(ICommandQueue commandQueue) : IEventHandler<MediaRequestApproved>
{
    public async Task HandleAsync(MediaRequestApproved domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent.DecidedByUserId == domainEvent.RequestedByUserId)
        {
            return;
        }

        var dedupKey = $"request-approved:{domainEvent.RequestId}";
        await commandQueue.EnqueueAsync(
            new RaiseNotificationCommand(
                NotificationKind.MediaRequestApproved, WorkId: null, domainEvent.Title, dedupKey, domainEvent.RequestedByUserId),
            idempotencyKey: $"notify:{dedupKey}",
            cancellationToken);
    }
}

/// <summary>The same for a rejection, with the reason the administrator gave.</summary>
public sealed class MediaRequestRejectedHandler(ICommandQueue commandQueue) : IEventHandler<MediaRequestRejected>
{
    public async Task HandleAsync(MediaRequestRejected domainEvent, CancellationToken cancellationToken = default)
    {
        var dedupKey = $"request-rejected:{domainEvent.RequestId}";
        await commandQueue.EnqueueAsync(
            new RaiseNotificationCommand(
                NotificationKind.MediaRequestRejected,
                WorkId: null,
                domainEvent.Title,
                dedupKey,
                domainEvent.RequestedByUserId,
                domainEvent.Reason),
            idempotencyKey: $"notify:{dedupKey}",
            cancellationToken);
    }
}
