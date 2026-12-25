using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Monitoring.Contracts;

namespace Cinomni.Monitoring.Messaging;

/// <summary>Lifts the cooldown of a target whose search nobody could answer. Idempotent, and a removed target is not an error.</summary>
public sealed class LiftSearchCooldownCommandHandler(IMonitoringCommands commands)
    : ICommandHandler<LiftSearchCooldownCommand>
{
    public async Task<Result> HandleAsync(LiftSearchCooldownCommand command, CancellationToken cancellationToken = default)
    {
        await commands.ClearTargetSearchCooldownAsync(new MonitoredTargetId(command.TargetId), cancellationToken);
        return Result.Success();
    }
}
