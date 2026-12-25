namespace Cinomni.Operations.Persistence;

/// <summary>
/// One administrative action, as the activity log keeps it. Append-only: nothing updates or deletes a
/// row except the retention purge.
/// <para>
/// Every column is a code, an id or a short label. A value that is a secret — a password, a token, an
/// API key, an indexer address with a key in it — never reaches this table, which is why
/// <see cref="Detail"/> is bounded and the writer takes only what the caller chose to name.
/// </para>
/// </summary>
public sealed class AdminAuditRecord
{
    public Guid Id { get; init; }

    public DateTimeOffset At { get; init; }

    /// <summary>The account that acted, as an opaque id; null for the installation acting by itself.</summary>
    public Guid? ActorId { get; init; }

    /// <summary>A dotted code such as <c>account.created</c>.</summary>
    public required string Action { get; init; }

    public required string SubjectType { get; init; }

    public string? SubjectId { get; init; }

    public string? SubjectLabel { get; init; }

    /// <summary><c>Succeeded</c> or <c>Failed</c>.</summary>
    public required string Outcome { get; init; }

    public string? Detail { get; init; }
}
