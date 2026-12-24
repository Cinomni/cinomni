using Cinomni.Import.Application;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Messaging;

/// <summary>Sets aside what an import has replaced (⇠ Library's MediaAssetRegistered).</summary>
public sealed class RecycleReplacedFilesCommandHandler(ReplacedFiles replaced) : ICommandHandler<RecycleReplacedFilesCommand>
{
    public Task<Result> HandleAsync(RecycleReplacedFilesCommand command, CancellationToken cancellationToken = default) =>
        replaced.RecycleAsync(command.AssetId, cancellationToken);
}
