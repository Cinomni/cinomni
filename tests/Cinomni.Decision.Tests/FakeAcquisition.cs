using Cinomni.Acquisition.Contracts;

namespace Cinomni.Decision.Tests;

/// <summary>
/// Stands in for Acquisition while deciding. It answers the one question the engine asks it, which releases were
/// already imported for a unit, and refuses every other read.
/// </summary>
internal sealed class FakeAcquisition : IAcquisitionQuery
{
    private readonly List<ImportedRelease> _imported = [];

    public void Imported(Guid unitId, string releaseGuid, string? releaseTitle = null, Guid? assetId = null) =>
        _imported.Insert(0, new ImportedRelease(unitId, releaseGuid, releaseTitle, assetId));

    public Task<IReadOnlyList<ImportedRelease>> ListImportedReleasesAsync(
        IReadOnlyCollection<Guid> unitIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ImportedRelease>>([.. _imported.Where(i => unitIds.Contains(i.UnitId))]);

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
