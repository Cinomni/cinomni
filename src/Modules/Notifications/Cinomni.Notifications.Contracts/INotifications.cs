using Cinomni.Kernel.Results;
using Cinomni.Kernel.Security;

namespace Cinomni.Notifications.Contracts;

/// <summary>
/// Read model over the in-app notification inbox. Every call is answered for one reader: they see the
/// notifications meant for their audience, and "read" means <em>they</em> read it — one account marking a
/// notification read never clears it for anyone else.
/// </summary>
public interface INotificationQuery
{
    Task<IReadOnlyList<Notification>> ListAsync(
        Viewer reader,
        bool unreadOnly,
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> UnreadCountAsync(Viewer reader, CancellationToken cancellationToken = default);
}

/// <summary>
/// Inbox actions: mark notifications read for one account. A notification the reader is not allowed to
/// see cannot be marked read, not even by id.
/// </summary>
public interface INotificationInbox
{
    Task MarkReadAsync(Viewer reader, Guid notificationId, CancellationToken cancellationToken = default);

    Task MarkAllReadAsync(Viewer reader, CancellationToken cancellationToken = default);
}

/// <summary>Manages the outbound delivery channels.</summary>
public interface INotificationChannels
{
    Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default);

    Task<Result<Guid>> AddAsync(NotificationChannelKind kind, string name, string target, CancellationToken cancellationToken = default);

    Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>One thing that needs a person right now, as the installation's watch found it.</summary>
/// <param name="Key">
/// Names this occurrence of the condition: the same while it lasts, different when it comes back after
/// having been put right. The inbox raises one notification per key.
/// </param>
/// <param name="Severity">The name of a <see cref="NotificationSeverity"/>.</param>
public sealed record AttentionNotice(string Key, string Severity, string Title, string Body);

/// <summary>
/// Keeps the administrators' inbox in step with what needs a person. It is given the whole current set:
/// what is new is raised once, what is still there is left alone, and what is gone — it recovered, or was
/// put right — is cleared from the inbox, so a notification never outlives its cause.
/// </summary>
public interface IAttentionNotices
{
    Task SyncAsync(IReadOnlyList<AttentionNotice> current, CancellationToken cancellationToken = default);
}
