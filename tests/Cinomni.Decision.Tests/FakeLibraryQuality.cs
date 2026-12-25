using Cinomni.Library.Contracts;

namespace Cinomni.Decision.Tests;

/// <summary>
/// Stands in for the library while deciding. It answers the two questions Decision asks it — what is
/// on disk for a unit, and what the file of an asset turned out to be — and refuses every other read, so a test that starts depending on more
/// of Library fails loudly instead of quietly widening the coupling between the two modules.
/// </summary>
internal sealed class FakeLibraryQuality(IReadOnlyDictionary<Guid, ReleaseQuality>? onDisk = null) : ILibraryQuery
{
    private readonly Dictionary<Guid, ReleaseQuality> _onDisk = onDisk is null ? [] : new(onDisk);
    private readonly List<RegisteredQuality> _registered = [];

    /// <summary>Puts a quality on disk for a unit, as an import would have.</summary>
    public FakeLibraryQuality Holding(Guid unitId, ReleaseQuality quality)
    {
        _onDisk[unitId] = quality;
        return this;
    }

    /// <summary>Records what the file an asset was registered with turned out to be.</summary>
    public FakeLibraryQuality Registered(Guid assetId, Guid unitId, ReleaseQuality quality)
    {
        _registered.Add(new RegisteredQuality(assetId, [unitId], quality));
        return this;
    }

    public Task<ReleaseQuality?> GetCurrentQualityAsync(Guid unitId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_onDisk.TryGetValue(unitId, out var quality) ? quality : null);

    public Task<IReadOnlyList<RegisteredQuality>> GetRegisteredQualitiesAsync(
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RegisteredQuality>>([.. _registered.Where(r => assetIds.Contains(r.AssetId))]);

    public Task<IReadOnlyList<MediaAssetSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<MediaAssetDetail?> GetAsync(MediaAssetId id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaAssetSummary>> GetByWorkAsync(Guid workId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitAsync(Guid unitId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitsAsync(
        IReadOnlyList<Guid> unitIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaVersionPath>> ListActiveVersionPathsAsync(
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<MediaAssetSummary?> FindActiveByPathAsync(string fullPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> FindActiveWorksUnderAsync(string directory, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
