using Cinomni.Acquisition.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Acquisition.Messaging;

/// <summary>Runs the periodic <see cref="SuperviseGoalsCommand"/>.</summary>
public sealed class SuperviseGoalsCommandHandler(GoalSupervisor supervisor) : ICommandHandler<SuperviseGoalsCommand>
{
    public async Task<Result> HandleAsync(SuperviseGoalsCommand command, CancellationToken cancellationToken = default)
    {
        await supervisor.SuperviseAsync(cancellationToken);
        return Result.Success();
    }
}
