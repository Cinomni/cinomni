using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.Catalog.Messaging;

/// <summary>
/// Counts a work again after files of it went missing (⇠ Library's MediaAssetAvailabilityChanged). The command
/// can be retried or run after the one saying the file is back, so Library is asked how things are now: a unit
/// that an active asset serves is available, whatever was said when the command was sent, and one whose file is
/// still expected is told apart from one that the library knows nothing of any more.
/// </summary>
public sealed class MarkUnitsUnavailableCommandHandler(ICatalogCommands commands, ILibraryQuery library)
    : ICommandHandler<MarkUnitsUnavailableCommand>
{
    public async Task<Result> HandleAsync(MarkUnitsUnavailableCommand command, CancellationToken cancellationToken = default)
    {
        var assets = await library.GetByUnitsAsync(command.UnitIds, cancellationToken);
        var served = UnitsOf(assets, MediaAssetState.Active);
        foreach (var unit in command.UnitIds.Where(served.Contains))
        {
            await MarkAvailableAsync(command.WorkId, unit, assets, cancellationToken);
        }

        var gone = command.UnitIds.Where(unit => !served.Contains(unit)).ToList();
        if (gone.Count > 0)
        {
            await commands.MarkUnitsUnavailableAsync(
                command.WorkId, gone, UnitsOf(assets, MediaAssetState.Missing), cancellationToken);
        }

        return Result.Success();
    }

    /// <summary>Changes nothing for a unit that is available already, which is how it is nearly always.</summary>
    private Task MarkAvailableAsync(
        Guid workId, Guid unit, IReadOnlyList<MediaAssetSummary> assets, CancellationToken cancellationToken) =>
        unit == workId
            ? commands.MarkWorkAvailableAsync(workId, targetId: Guid.Empty, cancellationToken)
            : commands.MarkEpisodeAvailableAsync(
                unit,
                assets.First(asset => asset.State == MediaAssetState.Active && asset.UnitIds?.Contains(unit) == true).Id.Value,
                targetId: Guid.Empty,
                cancellationToken);

    private static HashSet<Guid> UnitsOf(IReadOnlyList<MediaAssetSummary> assets, MediaAssetState state) =>
        [.. assets.Where(asset => asset.State == state).SelectMany(asset => asset.UnitIds ?? [])];
}
