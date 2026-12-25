using Cinomni.Import.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Messaging;

/// <summary>Hands out the waiting imports whose time has come (scheduled, every minute).</summary>
public sealed class RedriveDueImportsCommandHandler(ImportRecovery recovery, ImportGoals goals)
    : ICommandHandler<RedriveDueImportsCommand>
{
    public async Task<Result> HandleAsync(RedriveDueImportsCommand command, CancellationToken cancellationToken = default)
    {
        await recovery.RedriveDueAsync(cancellationToken);
        await goals.ForgetOldAttemptsAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Stops the imports of an attempt nobody waits for any more (⇠ Acquisition's events).</summary>
public sealed class StandDownImportsCommandHandler(ImportGoals goals) : ICommandHandler<StandDownImportsCommand>
{
    public async Task<Result> HandleAsync(StandDownImportsCommand command, CancellationToken cancellationToken = default)
    {
        await goals.StandDownAsync(command.IntentId, command.AttemptId, command.At, cancellationToken);
        return Result.Success();
    }
}
