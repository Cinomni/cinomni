using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Settings;

namespace Cinomni.Import.Messaging;

/// <summary>
/// Queues the scans that are due. It only asks for them, so it takes no time on the shared worker, and it
/// reads the interval now, so changing the setting needs no restart.
/// </summary>
public sealed class EnqueueLibraryScansCommandHandler(LibraryScanService scans, ILiveOptions<LibraryScanOptions> options)
    : ICommandHandler<EnqueueLibraryScansCommand>
{
    public async Task<Result> HandleAsync(EnqueueLibraryScansCommand command, CancellationToken cancellationToken = default)
    {
        await scans.RequestDueAsync(options.Current.Interval, cancellationToken);
        return Result.Success();
    }
}

/// <summary>Lets go of the files of a removed work (⇠ Catalog's WorkRemoved).</summary>
public sealed class ReleaseWorkFilesCommandHandler(LibraryWorkRelease release) : ICommandHandler<ReleaseWorkFilesCommand>
{
    public async Task<Result> HandleAsync(ReleaseWorkFilesCommand command, CancellationToken cancellationToken = default)
    {
        await release.ReleaseAsync(command.WorkId, command.FilesDeleted, cancellationToken);
        return Result.Success();
    }
}
