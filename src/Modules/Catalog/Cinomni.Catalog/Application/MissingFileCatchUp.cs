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
/// Finds the works and episodes whose file was already missing before the catalogue could tell that from never having
/// had one. Library is asked what it waits for, and only what the catalogue does not say yet is sent through the
/// command that a file going missing sends, which asks Library again. A second pass finds nothing left to do.
/// </summary>
public sealed class MissingFileCatchUp(CatalogDbContext dbContext, ILibraryQuery library, ICommandQueue commandQueue)
{
    /// <summary>Returns how many works were sent to be counted again.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var missing = await library.ListUnitsMissingAFileAsync(cancellationToken);
        if (missing.Count == 0)
        {
            return 0;
        }

        var unsaid = await UnsaidAsync(missing.ToList(), cancellationToken);
        var run = Uuid7.New();
        foreach (var work in unsaid.GroupBy(unit => unit.WorkId))
        {
            await commandQueue.EnqueueAsync(
                new MarkUnitsUnavailableCommand(work.Key, [.. work.Select(unit => unit.UnitId)]),
                idempotencyKey: $"mark-units-unavailable:catch-up:{run}:{work.Key}",
                cancellationToken);
        }

        return unsaid.Select(unit => unit.WorkId).Distinct().Count();
    }

    private async Task<List<(Guid WorkId, Guid UnitId)>> UnsaidAsync(List<Guid> units, CancellationToken cancellationToken)
    {
        var films = await dbContext.Works
            .Where(work => units.Contains(work.Id) && work.MissingFileCount == 0)
            .Select(work => work.Id)
            .ToListAsync(cancellationToken);
        var episodes = await dbContext.Episodes
            .Where(episode => units.Contains(episode.Id) && !episode.FileMissing)
            .Select(episode => new { episode.WorkId, episode.Id })
            .ToListAsync(cancellationToken);
        return [.. films.Select(film => (film, film)), .. episodes.Select(episode => (episode.WorkId, episode.Id))];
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
                logger.LogInformation("Counting the missing files of {Count} titles.", works);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Counting missing files failed; it runs again at the next start.");
        }
    }
}
