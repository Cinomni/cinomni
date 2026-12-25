namespace Cinomni.Kernel.Audit;

/// <summary>How an audited action ended.</summary>
public static class AdminAuditOutcome
{
    public const string Succeeded = "Succeeded";

    public const string Failed = "Failed";
}

/// <summary>
/// One administrative action, described with codes and ids and never with a value. The detail is for
/// things like a role name or a count; it is bounded by the store, and a secret, a password, a token, an
/// address or a path must never be put in it.
/// </summary>
/// <param name="ActorId">The account that did it, or <c>null</c> for the system itself.</param>
/// <param name="Action">A dotted code such as <c>account.created</c>; part of the contract.</param>
/// <param name="SubjectType">What it was done to: <c>account</c>, <c>backup</c>, <c>indexer</c> and so on.</param>
/// <param name="SubjectId">The subject's id when it has one.</param>
/// <param name="SubjectLabel">A short human label, such as a user name. Never a secret.</param>
/// <param name="Outcome">One of <see cref="AdminAuditOutcome"/>.</param>
/// <param name="Detail">A short non-secret note, such as a reason code.</param>
public sealed record AdminAuditEntry(
    Guid? ActorId,
    string Action,
    string SubjectType,
    string? SubjectId = null,
    string? SubjectLabel = null,
    string Outcome = AdminAuditOutcome.Succeeded,
    string? Detail = null);

/// <summary>
/// Records administrative actions in the activity log. Callable from any module. It writes through the
/// operations context, which shares the scoped connection: called inside a unit of work it commits with
/// the change it describes, and called outside one it is its own short write.
/// <para>
/// Recording never fails the action it describes after the fact: a log that cannot be written is logged
/// by the implementation, and the caller carries on.
/// </para>
/// </summary>
public interface IAdminAudit
{
    Task RecordAsync(AdminAuditEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>An audit that records nothing, for compositions that have no activity log.</summary>
public sealed class NullAdminAudit : IAdminAudit
{
    public Task RecordAsync(AdminAuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
