using Cinomni.Library.Contracts;

namespace Cinomni.Catalog.Tests;

/// <summary>
/// Stands in for the library while Catalog counts what plays. It knows only the assets a test serves and
/// answers the one read Catalog makes, by unit; any other read fails loudly.
/// </summary>
internal sealed class FakeLibraryQuery : ILibraryQuery
{
    private readonly List<MediaAssetSummary> _assets = [];

    /// <summary>An asset in the given state that serves <paramref name="unitIds"/>.</summary>
    public FakeLibraryQuery Serving(MediaAssetState state, params Guid[] unitIds)
    {
        _assets.Add(new MediaAssetSummary(new MediaAssetId(Guid.NewGuid()), unitIds[0], state, null, DateTimeOffset.UtcNow, unitIds));
        return this;
    }

    public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitsAsync(
        IReadOnlyList<Guid> unitIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MediaAssetSummary>>(
            [.. _assets.Where(asset => asset.UnitIds!.Any(unitIds.Contains))]);

    public Task<IReadOnlyList<MediaAssetSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<MediaAssetDetail?> GetAsync(MediaAssetId id, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaAssetSummary>> GetByWorkAsync(Guid workId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitAsync(Guid unitId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ReleaseQuality?> GetCurrentQualityAsync(Guid unitId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MediaVersionPath>> ListActiveVersionPathsAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<MediaAssetSummary?> FindActiveByPathAsync(string fullPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> FindActiveWorksUnderAsync(string directory, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
