using Cinomni.Downloads.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Downloads.Messaging;

/// <summary>Runs the periodic <see cref="CheckStorageCommand"/> (scheduler-driven).</summary>
public sealed class CheckStorageCommandHandler(StorageWatchService watch) : ICommandHandler<CheckStorageCommand>
{
    public async Task<Result> HandleAsync(CheckStorageCommand command, CancellationToken cancellationToken = default)
    {
        await watch.CheckAsync(cancellationToken);
        return Result.Success();
    }
}
