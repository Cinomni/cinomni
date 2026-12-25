using System.Text;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Operations.Audit;

/// <summary>
/// Writes the activity log through the operations context.
/// <para>
/// That context shares the scoped connection with every module's, so inside a unit of work the row
/// commits or rolls back with the change it describes. Outside one it is a short write of its own, and
/// then a failure is logged instead of thrown: a log that cannot be written must not undo the action it
/// describes after the fact. Inside a transaction the failure is left to propagate, because a change
/// that cannot be recorded should not commit.
/// </para>
/// <para>
/// Whatever a caller passes is bounded and stripped of control characters here, so a name with a line
/// break cannot forge a second entry in a log line or a CSV.
/// </para>
/// </summary>
public sealed class AdminAuditService(
    OperationsDbContext dbContext,
    TimeProvider clock,
    ILogger<AdminAuditService> logger) : IAdminAudit
{
    public const int MaxActionLength = 80;
    public const int MaxSubjectTypeLength = 40;
    public const int MaxSubjectIdLength = 200;
    public const int MaxSubjectLabelLength = 200;
    public const int MaxDetailLength = 300;

    public async Task RecordAsync(AdminAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var now = clock.GetUtcNow();
        var row = new AdminAuditRecord
        {
            Id = Uuid7.New(now),
            At = now,
            ActorId = entry.ActorId,
            Action = Bound(entry.Action, MaxActionLength) ?? "unknown",
            SubjectType = Bound(entry.SubjectType, MaxSubjectTypeLength) ?? "unknown",
            SubjectId = Bound(entry.SubjectId, MaxSubjectIdLength),
            SubjectLabel = Bound(entry.SubjectLabel, MaxSubjectLabelLength),
            Outcome = entry.Outcome == AdminAuditOutcome.Failed ? AdminAuditOutcome.Failed : AdminAuditOutcome.Succeeded,
            Detail = Bound(entry.Detail, MaxDetailLength),
        };

        dbContext.AdminAudit.Add(row);

        if (dbContext.Database.CurrentTransaction is not null)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception failure) when (failure is DbUpdateException or Npgsql.NpgsqlException or InvalidOperationException)
        {
            // Detached, or the failed insert is retried by the next unrelated save on this scope.
            dbContext.Entry(row).State = EntityState.Detached;
            logger.LogWarning(failure, "The activity log could not record {Action}; the action itself went ahead.", row.Action);
        }
    }

    /// <summary>Trims, removes control characters and cuts to a length. <c>null</c> for nothing.</summary>
    public static string? Bound(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var character in value.Trim())
        {
            if (cleaned.Length >= maxLength)
            {
                break;
            }

            cleaned.Append(char.IsControl(character) ? ' ' : character);
        }

        return cleaned.Length == 0 ? null : cleaned.ToString();
    }
}
