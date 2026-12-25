using Cinomni.Library.Contracts;

namespace Cinomni.Catalog.Tests;

/// <summary>
/// Stands in for the library while Catalog counts what plays. It knows only the assets a test serves and
/// answers the two reads Catalog makes, by unit and of what is missing; any other read fails loudly.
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

    /// <summary>The library holds nothing any more, until a test serves something again.</summary>
    public FakeLibraryQuery Forget()
    {
        _assets.Clear();
        return this;
    }

    public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitsAsync(
        IReadOnlyList<Guid> unitIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MediaAssetSummary>>(
            [.. _assets.Where(asset => asset.UnitIds!.Any(unitIds.Contains))]);

    public Task<IReadOnlyCollection<UnitHolding>> ListUnitHoldingsAsync(CancellationToken cancellationToken = default)
    {
        HashSet<Guid> In(MediaAssetState state) => [.. _assets.Where(asset => asset.State == state).SelectMany(asset => asset.UnitIds!)];
        var (played, missing) = (In(MediaAssetState.Active), In(MediaAssetState.Missing));
        return Task.FromResult<IReadOnlyCollection<UnitHolding>>(
        [
            .. _assets.SelectMany(asset => asset.UnitIds!).Distinct()
                .Select(unit => new UnitHolding(unit, played.Contains(unit), !played.Contains(unit) && missing.Contains(unit))),
        ]);
    }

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
