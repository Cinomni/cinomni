using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Persistence;
using Cinomni.Kernel.Failures;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Acquisition.Application;

/// <summary>Read model over the acquisition goals: their current state and full attempt/history trail.</summary>
public sealed class AcquisitionIntentQuery(AcquisitionDbContext dbContext) : IAcquisitionQuery
{
    public async Task<IReadOnlyList<AcquisitionIntentSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var intents = await dbContext.Intents
            .AsNoTracking()
            .OrderByDescending(i => i.CreatedAt)
            .ToListAsync(cancellationToken);

        return intents.Select(ToSummary).ToList();
    }

    public async Task<AcquisitionIntentPage> PageAsync(
        IReadOnlyCollection<IntentState> states,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var skip = Math.Max(offset, 0);
        var take = IntentPaging.Clamp(limit);
        var matching = dbContext.Intents.AsNoTracking();
        if (states.Count > 0)
        {
            matching = matching.Where(i => states.Contains(i.State));
        }

        var total = await matching.CountAsync(cancellationToken);
        var intents = await matching
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);
        return new AcquisitionIntentPage(intents.Select(ToSummary).ToList(), total, skip, take);
    }

    public async Task<IReadOnlyList<AcquisitionIntentSummary>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var intents = await dbContext.Intents
            .AsNoTracking()
            .Where(i => ids.Contains(i.Id))
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .ToListAsync(cancellationToken);
        return intents.Select(ToSummary).ToList();
    }

    public async Task<AcquisitionIntentSummary?> GetByTargetAsync(Guid targetId, CancellationToken cancellationToken = default)
    {
        var intent = await dbContext.Intents
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.TargetId == targetId, cancellationToken);

        return intent is null ? null : ToSummary(intent);
    }

    public async Task<AcquisitionIntentDetail?> GetAsync(Guid intentId, CancellationToken cancellationToken = default)
    {
        var intent = await dbContext.Intents
            .AsNoTracking()
            .Include(i => i.Attempts)
            .Include(i => i.History)
            .FirstOrDefaultAsync(i => i.Id == intentId, cancellationToken);

        if (intent is null)
        {
            return null;
        }

        var attempts = intent.Attempts
            .OrderBy(a => a.Ordinal)
            .Select(a => new AcquisitionAttemptSummary(
                new AcquisitionAttemptId(a.Id),
                a.Ordinal,
                a.ReleaseGuid,
                a.State,
                a.StartedAt,
                a.ClosedAt,
                a.FailureReason,
                a.ReleaseTitle is null
                    ? null
                    : new AttemptRelease(a.ReleaseTitle, a.IndexerName ?? string.Empty, a.Seeders, a.Leechers),
                a.FailureClass,
                a.FailureCode))
            .ToList();

        var history = intent.History
            .OrderBy(h => h.Seq)
            .Select(h => new AcquisitionHistoryEntry(h.Seq, h.FromState, h.ToState, h.Trigger, h.OccurredAt, h.Note))
            .ToList();

        return new AcquisitionIntentDetail(ToSummary(intent), attempts, history);
    }

    public async Task<IReadOnlyList<ImportedRelease>> ListImportedReleasesAsync(
        IReadOnlyCollection<Guid> unitIds,
        CancellationToken cancellationToken = default) =>
        await dbContext.Attempts
            .AsNoTracking()
            .Where(a => a.State == AttemptState.Imported)
            .SelectMany(
                a => a.Units.Where(u => unitIds.Contains(u.UnitId)),
                (a, u) => new { u.UnitId, a.ReleaseGuid, a.ReleaseTitle, a.LandedAssetId, a.ClosedAt, a.Id })
            .OrderByDescending(x => x.ClosedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => new ImportedRelease(x.UnitId, x.ReleaseGuid, x.ReleaseTitle, x.LandedAssetId))
            .ToListAsync(cancellationToken);

    internal static AcquisitionIntentSummary ToSummary(AcquisitionIntent intent) => new(
        new AcquisitionIntentId(intent.Id),
        intent.TargetId,
        intent.WorkId,
        intent.State,
        intent.AttemptCount,
        intent.MaxAttempts,
        intent.SelectedReleaseGuid,
        intent.UnitId,
        // A failure recorded before the class was is a release's, as every one was then.
        intent.LastFailureReason is { } reason
            ? new GoalFailure(
                reason, intent.LastFailureClass ?? FailureClass.Release, intent.LastFailureCode, intent.LastFailureAt)
            : null,
        intent.NextAction,
        intent.NextActionAt,
        intent.OutsideFailures);
}
