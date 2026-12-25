using Cinomni.Library.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Stamps the work onto resume points written before progress recorded one. Members only see rows whose
/// work they may see, so a row without a work reads as absent for them; this brings the old ones back
/// without waiting for each title to be played again. A row whose file has since gone stays as it is,
/// and the pass keys on the row so it never asks about the same one twice.
/// </summary>
public sealed class ProgressBackfill(PlaybackDbContext dbContext, ILibraryQuery library)
{
    private const int BatchSize = 200;

    /// <summary>Returns how many rows were stamped.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var stamped = 0;
        (Guid UserId, Guid AssetId)? after = null;

        while (true)
        {
            dbContext.ChangeTracker.Clear();
            var query = dbContext.Progress.Where(p => p.WorkId == null);
            if (after is { } last)
            {
                query = query.Where(p => p.UserId > last.UserId || (p.UserId == last.UserId && p.AssetId > last.AssetId));
            }

            var rows = await query.OrderBy(p => p.UserId).ThenBy(p => p.AssetId).Take(BatchSize).ToListAsync(cancellationToken);
            if (rows.Count == 0)
            {
                return stamped;
            }

            var byAsset = new Dictionary<Guid, MediaAssetDetail?>();
            foreach (var row in rows)
            {
                if (!byAsset.TryGetValue(row.AssetId, out var asset))
                {
                    asset = await library.GetAsync(new MediaAssetId(row.AssetId), cancellationToken);
                    byAsset[row.AssetId] = asset;
                }

                if (asset is not null)
                {
                    row.Correlate(asset.Asset.WorkId, asset.UnitIds?.FirstOrDefault());
                    stamped++;
                }
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            after = (rows[^1].UserId, rows[^1].AssetId);
        }
    }
}

/// <summary>Runs <see cref="ProgressBackfill"/> once when the host starts; a failure is logged and the next start tries again.</summary>
public sealed class ProgressBackfillService(IServiceScopeFactory scopeFactory, ILogger<ProgressBackfillService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var stamped = await scope.ServiceProvider.GetRequiredService<ProgressBackfill>().RunAsync(stoppingToken);
            if (stamped > 0)
            {
                logger.LogInformation("Stamped the work onto {Count} older resume points.", stamped);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Stamping the work onto older resume points failed; it runs again at the next start.");
        }
    }
}
