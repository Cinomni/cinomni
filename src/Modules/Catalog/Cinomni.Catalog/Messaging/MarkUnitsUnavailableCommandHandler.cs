using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.Catalog.Messaging;

/// <summary>
/// Counts a work again after files of it went missing (⇠ Library's MediaAssetAvailabilityChanged). The command
/// can be retried or run after the one saying the file is back, so Library is asked how things are now: a unit
/// that an active asset serves is left alone, and one whose file is still expected is told apart from one that the
/// library knows nothing of any more.
/// </summary>
public sealed class MarkUnitsUnavailableCommandHandler(ICatalogCommands commands, ILibraryQuery library)
    : ICommandHandler<MarkUnitsUnavailableCommand>
{
    public async Task<Result> HandleAsync(MarkUnitsUnavailableCommand command, CancellationToken cancellationToken = default)
    {
        var assets = await library.GetByUnitsAsync(command.UnitIds, cancellationToken);
        var served = UnitsOf(assets, MediaAssetState.Active);
        var gone = command.UnitIds.Where(unit => !served.Contains(unit)).ToList();
        if (gone.Count > 0)
        {
            await commands.MarkUnitsUnavailableAsync(
                command.WorkId, gone, UnitsOf(assets, MediaAssetState.Missing), cancellationToken);
        }

        return Result.Success();
    }

    private static HashSet<Guid> UnitsOf(IReadOnlyList<MediaAssetSummary> assets, MediaAssetState state) =>
        [.. assets.Where(asset => asset.State == state).SelectMany(asset => asset.UnitIds ?? [])];
}
