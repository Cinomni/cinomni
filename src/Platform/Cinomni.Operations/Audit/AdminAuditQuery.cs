using System.Globalization;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Operations.Audit;

/// <summary>One line of the activity log, whichever table it came from.</summary>
/// <param name="Id">The row's id, unique across both sources.</param>
/// <param name="At">When it happened.</param>
/// <param name="ActorId">Who did it; null for the installation itself.</param>
/// <param name="Source"><c>admin</c> for an administrative action, <c>setting</c> for a setting change.</param>
/// <param name="Action">A dotted code.</param>
/// <param name="SubjectType">What it was done to.</param>
/// <param name="SubjectId">The subject's id, or a setting's key.</param>
/// <param name="SubjectLabel">A short label for the subject.</param>
/// <param name="Outcome"><c>Succeeded</c> or <c>Failed</c>.</param>
/// <param name="Detail">A short non-secret note. For a secret setting it is the fingerprint, never the value.</param>
public sealed record AuditLine(
    Guid Id,
    DateTimeOffset At,
    Guid? ActorId,
    string Source,
    string Action,
    string SubjectType,
    string? SubjectId,
    string? SubjectLabel,
    string Outcome,
    string? Detail);

/// <summary>A page of the activity log and the cursor of the next one.</summary>
public sealed record AuditPage(IReadOnlyList<AuditLine> Items, string? NextCursor);

/// <summary>
/// Reads the activity log: administrative actions and setting changes in one list, newest first, paged
/// by a cursor so a reader never skips or repeats a line while new ones arrive.
/// </summary>
public sealed class AdminAuditQuery(OperationsDbContext dbContext, IEnumerable<SettingDefinition> definitions)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    private const int MaxValueLength = 120;

    /// <param name="limit">How many lines; bounded to <see cref="MaxLimit"/>.</param>
    /// <param name="cursor">The previous page's <see cref="AuditPage.NextCursor"/>, or <c>null</c> for the newest.</param>
    /// <returns>The page, or <c>null</c> when the cursor is not one this query issued.</returns>
    public async Task<AuditPage?> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        DateTimeOffset? beforeAt = null;
        Guid beforeId = Guid.Empty;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryParseCursor(cursor, out var parsedAt, out beforeId))
            {
                return null;
            }

            beforeAt = parsedAt;
        }

        var admin = dbContext.AdminAudit.AsNoTracking();
        var settings = dbContext.SettingAudits.AsNoTracking();
        if (beforeAt is { } at)
        {
            admin = admin.Where(a => a.At < at || (a.At == at && a.Id.CompareTo(beforeId) < 0));
            settings = settings.Where(a => a.ChangedAt < at || (a.ChangedAt == at && a.Id.CompareTo(beforeId) < 0));
        }

        var adminRows = await admin
            .OrderByDescending(a => a.At).ThenByDescending(a => a.Id)
            .Take(take + 1)
            .ToListAsync(cancellationToken);
        var settingRows = await settings
            .OrderByDescending(a => a.ChangedAt).ThenByDescending(a => a.Id)
            .Take(take + 1)
            .ToListAsync(cancellationToken);

        var secretKeys = definitions.Where(d => d.IsSecret).Select(d => d.Key).ToHashSet(StringComparer.Ordinal);

        var merged = adminRows.Select(row => new AuditLine(
                row.Id, row.At, row.ActorId, "admin", row.Action, row.SubjectType, row.SubjectId, row.SubjectLabel, row.Outcome, row.Detail))
            .Concat(settingRows.Select(row => ToLine(row, secretKeys.Contains(row.Key))))
            .OrderByDescending(line => line.At).ThenByDescending(line => line.Id)
            .ToList();

        var page = merged.Take(take).ToList();
        var next = merged.Count > take ? FormatCursor(page[^1]) : null;
        return new AuditPage(page, next);
    }

    private static AuditLine ToLine(SettingAudit row, bool isSecret)
    {
        var action = row.Action == SettingAuditAction.Cleared ? "setting.cleared" : "setting.changed";

        // A secret's display is its fingerprint already; the value of a plain setting is shown, bounded.
        // Nothing is ever composed from a secret row's old or new text beyond that fingerprint.
        var detail = isSecret
            ? row.NewDisplay is { } fingerprint ? $"fingerprint {fingerprint}" : "secret cleared"
            : Compose(row.OldDisplay, row.NewDisplay);

        return new AuditLine(
            row.Id, row.ChangedAt, row.ChangedBy, "setting", action, "setting", row.Key, row.Key, AdminAuditOutcomeText, detail);
    }

    private const string AdminAuditOutcomeText = "Succeeded";

    private static string? Compose(string? oldValue, string? newValue)
    {
        var from = Short(oldValue);
        var to = Short(newValue);
        return (from, to) switch
        {
            (null, null) => null,
            (null, _) => $"set to {to}",
            (_, null) => $"was {from}, now unset",
            _ => $"{from} -> {to}",
        };
    }

    private static string? Short(string? value) =>
        AdminAuditService.Bound(value, MaxValueLength);

    private static string FormatCursor(AuditLine line) =>
        $"{line.At.UtcTicks.ToString(CultureInfo.InvariantCulture)}.{line.Id:N}";

    private static bool TryParseCursor(string cursor, out DateTimeOffset at, out Guid id)
    {
        at = default;
        id = default;

        var parts = cursor.Split('.', 2);
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks is < 0 or > 3_155_378_975_999_999_999L
            || !Guid.TryParseExact(parts[1], "N", out id))
        {
            return false;
        }

        at = new DateTimeOffset(ticks, TimeSpan.Zero);
        return true;
    }
}
