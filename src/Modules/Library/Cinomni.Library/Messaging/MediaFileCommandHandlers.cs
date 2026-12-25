using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.Library.Messaging;

/// <summary>Runs <see cref="AttachMediaFileCommand"/> through the library service.</summary>
public sealed class AttachMediaFileCommandHandler(ILibraryCommands commands) : ICommandHandler<AttachMediaFileCommand>
{
    public async Task<Result> HandleAsync(AttachMediaFileCommand command, CancellationToken cancellationToken = default)
    {
        await commands.AttachMediaFileAsync(
            new AttachMediaFileRequest(
                command.AssetId,
                command.WorkId,
                command.UnitIds,
                command.FullPath,
                command.Size,
                command.Streams,
                command.Revision,
                command.Origin,
                command.Quality,
                command.Edition,
                command.DurationSeconds,
                command.Bitrate),
            cancellationToken);
        return Result.Success();
    }
}

/// <summary>Runs <see cref="TakeMediaFileAwayCommand"/> through the library service.</summary>
public sealed class TakeMediaFileAwayCommandHandler(ILibraryCommands commands) : ICommandHandler<TakeMediaFileAwayCommand>
{
    public async Task<Result> HandleAsync(TakeMediaFileAwayCommand command, CancellationToken cancellationToken = default)
    {
        await (command.ForGood
            ? commands.ForgetFileAsync(command.AssetId, command.Revision, cancellationToken)
            : commands.MarkFileMissingAsync(command.AssetId, command.Revision, cancellationToken));
        return Result.Success();
    }
}
