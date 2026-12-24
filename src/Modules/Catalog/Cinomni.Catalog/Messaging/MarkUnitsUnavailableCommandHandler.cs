using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Catalog.Messaging;

/// <summary>Counts a work again after files of it went missing (⇠ Library's MediaAssetAvailabilityChanged).</summary>
public sealed class MarkUnitsUnavailableCommandHandler(ICatalogCommands commands)
    : ICommandHandler<MarkUnitsUnavailableCommand>
{
    public async Task<Result> HandleAsync(MarkUnitsUnavailableCommand command, CancellationToken cancellationToken = default)
    {
        await commands.MarkUnitsUnavailableAsync(command.WorkId, command.UnitIds, cancellationToken);
        return Result.Success();
    }
}
