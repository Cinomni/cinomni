using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Messaging;
using Cinomni.Catalog.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Catalog.Application;

/// <summary>
/// Finds the works and episodes of which the catalogue does not say what the library plays: from before it could tell
/// a missing file from never having had one, or from before a file that was replaced took what else it held with it.
/// Only those are sent through the command that a file going missing sends, which asks Library again. A second pass
/// finds nothing left to do.
/// </summary>
public sealed class MissingFileCatchUp(CatalogDbContext dbContext, ILibraryQuery library, ICommandQueue commandQueue)
{
    /// <summary>What the catalogue says of a film or an episode.</summary>
    private sealed record Unit(Guid WorkId, Guid Id, bool HasAsset, bool FileMissing);

    /// <summary>Returns how many works were sent to be counted again.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var holdings = (await library.ListUnitHoldingsAsync(cancellationToken)).ToDictionary(holding => holding.UnitId);
        var wrong = (await ListUnitsAsync(holdings, cancellationToken))
            .Where(unit => IsWrong(unit, holdings.GetValueOrDefault(unit.Id)))
            .GroupBy(unit => unit.WorkId)
            .ToList();

        var run = Uuid7.New();
        foreach (var work in wrong)
        {
            await commandQueue.EnqueueAsync(
                new MarkUnitsUnavailableCommand(work.Key, [.. work.Select(unit => unit.Id)]),
                idempotencyKey: $"mark-units-unavailable:catch-up:{run}:{work.Key}",
                cancellationToken);
        }

        return wrong.Count;
    }

    /// <summary>
    /// A unit the library has no record of and that is said to be available is left as it is: it was imported before
    /// units were recorded, or its file is being registered at this moment. One said to be missing a file is wrong
    /// then, because nobody waits for it.
    /// </summary>
    private static bool IsWrong(Unit unit, UnitHolding? holding) => holding switch
    {
        null => unit.FileMissing,
        { IsPlayed: true } => !unit.HasAsset,
        _ => unit.HasAsset || unit.FileMissing != holding.IsExpected,
    };

    /// <summary>
    /// The films and episodes that can be wrong: those the catalogue says anything about, and those the library plays
    /// or waits for.
    /// </summary>
    private async Task<List<Unit>> ListUnitsAsync(
        IReadOnlyDictionary<Guid, UnitHolding> holdings, CancellationToken cancellationToken)
    {
        var units = await dbContext.Works.AsNoTracking()
            .Where(work => work.Kind == WorkKind.Movie)
            .Select(work => new Unit(work.Id, work.Id, work.HasAsset, work.MissingFileCount > 0))
            .ToListAsync(cancellationToken);
        units.AddRange(await dbContext.Episodes.AsNoTracking()
            .Where(episode => episode.HasAsset || episode.FileMissing)
            .Select(episode => new Unit(episode.WorkId, episode.Id, episode.HasAsset, episode.FileMissing))
            .ToListAsync(cancellationToken));

        var unsaid = holdings.Values.Where(holding => holding.IsPlayed || holding.IsExpected).Select(holding => holding.UnitId)
            .Except(units.Select(unit => unit.Id))
            .ToList();
        if (unsaid.Count > 0)
        {
            units.AddRange(await dbContext.Episodes.AsNoTracking()
                .Where(episode => unsaid.Contains(episode.Id))
                .Select(episode => new Unit(episode.WorkId, episode.Id, episode.HasAsset, episode.FileMissing))
                .ToListAsync(cancellationToken));
        }

        return units;
    }
}

/// <summary>Runs <see cref="MissingFileCatchUp"/> once when the host starts; a failure is logged and the next start tries again.</summary>
public sealed class MissingFileCatchUpService(IServiceScopeFactory scopeFactory, ILogger<MissingFileCatchUpService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var works = await scope.ServiceProvider.GetRequiredService<MissingFileCatchUp>().RunAsync(stoppingToken);
            if (works > 0)
            {
                logger.LogInformation("Counting the files of {Count} titles again.", works);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Comparing the catalogue with the library failed; it runs again at the next start.");
        }
    }
}
