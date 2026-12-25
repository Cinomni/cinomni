using Cinomni.Import.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Messaging;

/// <summary>Carries out what an administrator asked for on one import, in the worker that drives them all.</summary>
public sealed class ImportActionCommandHandlers(ImportActions actions)
    : ICommandHandler<RetryImportByHandCommand>,
        ICommandHandler<RematchImportCommand>,
        ICommandHandler<DiscardImportCommand>
{
    public async Task<Result> HandleAsync(RetryImportByHandCommand command, CancellationToken cancellationToken = default)
    {
        await actions.ApplyAsync(command, cancellationToken);
        return Result.Success();
    }

    public async Task<Result> HandleAsync(RematchImportCommand command, CancellationToken cancellationToken = default)
    {
        await actions.ApplyAsync(command, cancellationToken);
        return Result.Success();
    }

    public async Task<Result> HandleAsync(DiscardImportCommand command, CancellationToken cancellationToken = default)
    {
        await actions.ApplyAsync(command, cancellationToken);
        return Result.Success();
    }
}
