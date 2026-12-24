using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Subtitles.Application;

namespace Cinomni.Subtitles.Messaging;

/// <summary>Records the subtitles beside an adopted file (⇠ MediaAssetRegistered).</summary>
public sealed class RecordStoredSubtitlesCommandHandler(StoredSubtitles stored)
    : ICommandHandler<RecordStoredSubtitlesCommand>
{
    public async Task<Result> HandleAsync(RecordStoredSubtitlesCommand command, CancellationToken cancellationToken = default)
    {
        await stored.RecordAsync(command.AssetId, cancellationToken);
        return Result.Success();
    }
}
