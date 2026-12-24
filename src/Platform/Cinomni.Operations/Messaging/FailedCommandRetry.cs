using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Operations.Messaging;

/// <summary>The answers of <see cref="FailedCommandRetry"/> a caller maps to HTTP.</summary>
public static class FailedCommandErrors
{
    public const string NotFound = "operations.command_not_found";

    public const string NotFailed = "operations.command_not_failed";
}

/// <summary>
/// Gives a command that spent its attempts another full set, once whatever was wrong has been put right.
/// The command is the same row with the same payload and key, so everything that made it safe to run twice
/// still holds, and the activity log says who asked. Asking twice changes nothing the second time.
/// </summary>
public sealed class FailedCommandRetry(OperationsDbContext dbContext, IUnitOfWork unitOfWork, IAdminAudit audit)
{
    public async Task<Result> RetryAsync(Guid commandId, Guid? actorId, CancellationToken cancellationToken = default)
    {
        var type = await dbContext.Commands
            .AsNoTracking()
            .Where(c => c.Id == commandId)
            .Select(c => new { c.CommandType, c.State })
            .FirstOrDefaultAsync(cancellationToken);
        if (type is null)
        {
            return Result.Failure(new Error(FailedCommandErrors.NotFound, "No command has this id."));
        }

        if (type.State != CommandState.Failed)
        {
            return Result.Failure(new Error(
                FailedCommandErrors.NotFailed, "This command is not failed: it is queued, running or already done."));
        }

        var requeued = 0;
        await unitOfWork.ExecuteAsync(async token =>
        {
            requeued = await dbContext.Commands
                .Where(c => c.Id == commandId && c.State == CommandState.Failed)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(c => c.State, CommandState.Queued)
                        .SetProperty(c => c.Attempts, 0)
                        .SetProperty(c => c.RunAfter, (DateTimeOffset?)null),
                    token);
            if (requeued > 0)
            {
                await audit.RecordAsync(
                    new AdminAuditEntry(actorId, "operations.command_retried", "command", commandId.ToString(), Detail: type.CommandType),
                    token);
            }
        }, cancellationToken);

        // Another administrator got there first: the command is queued, which is what was asked for.
        return Result.Success();
    }
}
