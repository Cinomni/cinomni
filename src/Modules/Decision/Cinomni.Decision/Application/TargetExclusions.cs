using Cinomni.Decision.Contracts;
using Cinomni.Decision.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Decision.Application;

/// <summary>Lists and lifts the releases a failed attempt put out of reach of one target.</summary>
public sealed class TargetExclusions(DecisionDbContext dbContext, IUnitOfWork unitOfWork) : ITargetExclusions
{
    private const int Limit = 200;

    public async Task<IReadOnlyList<TargetExclusion>> ListAsync(Guid targetId, CancellationToken cancellationToken = default) =>
        await dbContext.ReleaseExclusions
            .AsNoTracking()
            .Where(x => x.TargetId == targetId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(Limit)
            .Select(x => new TargetExclusion(x.Id, x.TargetId, x.ReleaseGuid, x.Reason, x.CreatedAt))
            .ToListAsync(cancellationToken);

    public async Task<Result> LiftAsync(Guid exclusionId, CancellationToken cancellationToken = default)
    {
        await unitOfWork.ExecuteAsync(
            token => dbContext.ReleaseExclusions.Where(x => x.Id == exclusionId).ExecuteDeleteAsync(token),
            cancellationToken);
        return Result.Success();
    }
}
