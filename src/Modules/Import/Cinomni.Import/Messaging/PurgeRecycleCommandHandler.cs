using Cinomni.Import.Application;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Settings;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Messaging;

/// <summary>
/// Applies the opt-in retention window to the recycle folder. The window is read live, so an
/// administrator who turns it on or off is heard by the next run without a restart; at zero nothing is
/// looked at. What it removes is decided and confined by <see cref="RecycleFolder"/>. Skipped while the
/// configured library is one Cinomni may not write to: a folder of that name in it is somebody else's bin.
/// </summary>
public sealed class PurgeRecycleCommandHandler(
    RecycleFolder recycle,
    IManagedLibrary managedLibrary,
    InterruptedReplacements interrupted,
    ILiveOptions<RecycleOptions> options,
    IAdminAudit audit,
    ILogger<PurgeRecycleCommandHandler> logger) : ICommandHandler<PurgeRecycleCommand>
{
    public async Task<Result> HandleAsync(PurgeRecycleCommand command, CancellationToken cancellationToken = default)
    {
        var days = options.Current.RetentionDays;
        if (days <= 0)
        {
            return Result.Success();
        }

        if (await managedLibrary.FindProblemAsync(cancellationToken) is not null)
        {
            logger.LogWarning("The recycle folder was not emptied: the configured library may not be written to.");
            return Result.Success();
        }

        var result = recycle.Purge(days, await interrupted.ListWaitingAsync(cancellationToken), cancellationToken);
        if (result.Removed == 0 && result.Failed == 0)
        {
            return Result.Success();
        }

        logger.LogInformation(
            "Recycle folder retention removed {Removed} files ({Bytes} bytes); {Failed} could not be removed.",
            result.Removed, result.RemovedBytes, result.Failed);

        await audit.RecordAsync(
            new AdminAuditEntry(
                ActorId: null,
                Action: "storage.recycle_purged",
                SubjectType: "recycle",
                Detail: $"retention days={days}; removed={result.Removed}; bytes={result.RemovedBytes}; failed={result.Failed}",
                Outcome: result.Failed == 0 ? AdminAuditOutcome.Succeeded : AdminAuditOutcome.Failed),
            cancellationToken);
        return Result.Success();
    }
}
