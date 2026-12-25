using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Monitoring.Contracts;
using Cinomni.Operations.Messaging;

namespace Cinomni.Monitoring.Messaging;

/// <summary>
/// Lifts a target's search cooldown and brings the next sweep forward. The sweep still decides what is
/// asked, so the per-work quota and the season-or-episode choice apply as on any other tick.
/// <para>
/// The sweep is asked for at the next whole minute: every target that becomes due within the same minute
/// shares it, and it runs after all of them have had their cooldown lifted.
/// </para>
/// </summary>
public sealed class SearchTargetAgainCommandHandler(
    IMonitoringCommands commands,
    ICommandQueue commandQueue,
    TimeProvider clock)
    : ICommandHandler<SearchTargetAgainCommand>
{
    public async Task<Result> HandleAsync(SearchTargetAgainCommand command, CancellationToken cancellationToken = default)
    {
        var cleared = await commands.ClearTargetSearchCooldownAsync(
            new MonitoredTargetId(command.TargetId), cancellationToken);
        if (cleared.IsFailure)
        {
            return Result.Success(); // the target was removed meanwhile; there is nothing left to search for
        }

        var minute = (clock.GetUtcNow().ToUnixTimeSeconds() / 60) + 1;
        await commandQueue.EnqueueAtAsync(
            new EvaluateMissingCommand(),
            idempotencyKey: $"evaluate-missing:due:{minute}",
            DateTimeOffset.FromUnixTimeSeconds(minute * 60),
            cancellationToken);
        return Result.Success();
    }
}
