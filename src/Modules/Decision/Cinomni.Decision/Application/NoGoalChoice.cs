using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Results;

namespace Cinomni.Decision.Application;

/// <summary>The goal choice of a composition without Acquisition: nothing stands in the way of a release.</summary>
internal sealed class NoGoalChoice : IGoalChoice
{
    public Task<Result> ClearTheWayAsync(
        Guid targetId, IReadOnlyList<Guid>? unitIds = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}
