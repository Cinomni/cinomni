using Cinomni.Catalog.Messaging;
using Cinomni.Operations.Messaging;

namespace Cinomni.Catalog.EventHandlers;

/// <summary>
/// Turns "this asset now plays these units" into the commands that record it.
/// <para>
/// An event handler runs inside the relay's transaction and cannot query the database, so it cannot ask
/// whether the work is a movie or a series. It does not have to: publishers send <c>[workId]</c> for a movie
/// and the episode ids for a series, so units that are not the work itself are episodes.
/// </para>
/// </summary>
internal static class AvailableUnits
{
    /// <param name="occurrence">
    /// What makes the keys of this event its own: the asset, and its revision where the same asset can
    /// become available more than once.
    /// </param>
    public static async Task EnqueueAsync(
        ICommandQueue commandQueue,
        Guid workId,
        IEnumerable<Guid> unitIds,
        Guid assetId,
        Guid targetId,
        string occurrence,
        CancellationToken cancellationToken)
    {
        var episodeIds = unitIds
            .Where(unitId => unitId != workId && unitId != Guid.Empty)
            .Distinct()
            .ToList();

        // The movie path: one command, keyed on the asset. A pre-series row with no units at all
        // deserializes into exactly this branch too.
        if (episodeIds.Count == 0)
        {
            await commandQueue.EnqueueAsync(
                new MarkWorkAvailableCommand(workId, targetId),
                idempotencyKey: $"mark-work-available:{occurrence}",
                cancellationToken);
            return;
        }

        // One command per unit, each with its own key: keying the fan-out on the asset alone would
        // deduplicate every episode of a season pack but the first.
        foreach (var episodeId in episodeIds)
        {
            await commandQueue.EnqueueAsync(
                new MarkEpisodeAvailableCommand(episodeId, assetId, targetId),
                idempotencyKey: $"mark-episode-available:{occurrence}:{episodeId}",
                cancellationToken);
        }
    }
}
