using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;

namespace Cinomni.Downloads.Messaging;

/// <summary>Deletes the files of a download whose import was discarded (⇠ Import's ImportDiscarded).</summary>
public sealed class DiscardFilesCommandHandler(DownloadService service) : ICommandHandler<DiscardFilesCommand>
{
    public async Task<Result> HandleAsync(DiscardFilesCommand command, CancellationToken cancellationToken = default)
    {
        await service.DiscardFilesAsync(new DownloadTaskId(command.DownloadTaskId), cancellationToken);
        return Result.Success();
    }
}
