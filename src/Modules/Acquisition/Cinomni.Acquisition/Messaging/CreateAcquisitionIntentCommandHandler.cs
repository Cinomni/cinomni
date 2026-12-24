using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Acquisition;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Acquisition.Messaging;

/// <summary>Runs <see cref="CreateAcquisitionIntentCommand"/> through the module's command service.</summary>
public sealed class CreateAcquisitionIntentCommandHandler(IAcquisitionCommands commands, IAcquisitionAvailability availability)
    : ICommandHandler<CreateAcquisitionIntentCommand>
{
    public async Task<Result> HandleAsync(
        CreateAcquisitionIntentCommand command,
        CancellationToken cancellationToken = default)
    {
        // A goal needs somewhere to send its release. With no download engine none is made, so monitoring
        // a title on a playback-only installation records the wish and starts nothing that can only fail.
        if (!availability.IsAvailable)
        {
            return Result.Success();
        }

        await commands.CreateIntentAsync(
            command.TargetId, command.WorkId, command.Mode, command.UnitId, cancellationToken);
        return Result.Success();
    }
}

/// <summary>Meets every goal whose unit landed (⇠ Import's ImportCompleted).</summary>
public sealed class MarkUnitsSatisfiedCommandHandler(IAcquisitionCommands commands)
    : ICommandHandler<MarkUnitsSatisfiedCommand>
{
    public async Task<Result> HandleAsync(
        MarkUnitsSatisfiedCommand command,
        CancellationToken cancellationToken = default)
    {
        await commands.MarkUnitsSatisfiedAsync(command.UnitIds, command.AssetId, cancellationToken);
        return Result.Success();
    }
}
