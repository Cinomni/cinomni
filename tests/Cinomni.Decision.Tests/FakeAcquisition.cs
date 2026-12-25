using Cinomni.Acquisition.Contracts;

namespace Cinomni.Decision.Tests;

/// <summary>
/// Stands in for Acquisition while deciding. It answers the one question the engine asks it, which releases were
/// already imported for a unit, and refuses every other read.
/// </summary>
internal sealed class FakeAcquisition : IAcquisitionQuery
{
    private readonly List<(Guid UnitId, string ReleaseGuid)> _imported = [];

    public void Imported(Guid unitId, string releaseGuid) => _imported.Add((unitId, releaseGuid));

    public Task<IReadOnlySet<string>> ListImportedReleasesAsync(
        IReadOnlyCollection<Guid> unitIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(
            _imported.Where(i => unitIds.Contains(i.UnitId)).Select(i => i.ReleaseGuid).ToHashSet(StringComparer.Ordinal));

    public Task<IReadOnlyList<AcquisitionIntentSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<AcquisitionIntentPage> PageAsync(
        IReadOnlyCollection<IntentState> states, int offset, int limit, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<AcquisitionIntentSummary>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<AcquisitionIntentSummary?> GetByTargetAsync(Guid targetId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<AcquisitionIntentDetail?> GetAsync(Guid intentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
