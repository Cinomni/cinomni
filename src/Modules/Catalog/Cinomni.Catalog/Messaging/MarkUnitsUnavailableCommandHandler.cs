using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.Catalog.Messaging;

/// <summary>
/// Counts a work again after files of it went missing (⇠ Library's MediaAssetAvailabilityChanged). The command
/// can be retried or run after the one saying the file is back, so Library is asked what plays now and a unit
/// that an active asset serves is left alone.
/// </summary>
public sealed class MarkUnitsUnavailableCommandHandler(ICatalogCommands commands, ILibraryQuery library)
    : ICommandHandler<MarkUnitsUnavailableCommand>
{
    public async Task<Result> HandleAsync(MarkUnitsUnavailableCommand command, CancellationToken cancellationToken = default)
    {
        var served = (await library.GetByUnitsAsync(command.UnitIds, cancellationToken))
            .Where(asset => asset.State == MediaAssetState.Active)
            .SelectMany(asset => asset.UnitIds ?? [])
            .ToHashSet();
        var gone = command.UnitIds.Where(unit => !served.Contains(unit)).ToList();
        if (gone.Count > 0)
        {
            await commands.MarkUnitsUnavailableAsync(command.WorkId, gone, cancellationToken);
        }

        return Result.Success();
    }
}
