using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Host.Operations;

/// <summary>
/// Whether this installation needs the download engine it has, read from what is recorded and nothing else: an
/// administrator chose to only play, no transfer is with the engine and no title is being acquired. Until all
/// three hold, an engine that does not answer is a fault and is reported as one.
/// </summary>
internal sealed class DownloadEngineUse(OperationsDbContext dbContext, IDownloadQuery downloads, IAcquisitionQuery goals)
{
    /// <summary>The setup reason of an engine nothing uses.</summary>
    public const string NotUsedCode = "downloads.not_used";

    public async Task<bool> IsNeededAsync(CancellationToken cancellationToken = default)
    {
        var playbackOnly = await dbContext.SetupDecisions
            .AsNoTracking()
            .AnyAsync(decision => decision.Step == SetupChecklist.PlaybackOnlyId, cancellationToken);

        return !playbackOnly
            || (await downloads.ListActiveAsync(cancellationToken)).Count > 0
            || (await goals.ListAsync(cancellationToken)).Any(goal =>
                goal.State is not (IntentState.Available or IntentState.Exhausted or IntentState.Cancelled));
    }
}
