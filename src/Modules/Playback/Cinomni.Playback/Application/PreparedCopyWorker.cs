using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Runs <see cref="PreparedCopyProcessor"/> in the background, owned by this module, one copy at a time.
/// <para>
/// Not on the shared command worker, for the reason <see cref="PictureAreaWorker"/> is not: one pass can
/// take hours. The queued rows live in this module's schema, so the work survives a restart, and the
/// pieces a pass finished survive it on disk. Every few hours, and once on start, the copies are brought
/// in line with the library and the disk. A test host does not start hosted services and drives the
/// processor itself.
/// </para>
/// </summary>
public sealed class PreparedCopyWorker(IServiceScopeFactory scopeFactory, ILogger<PreparedCopyWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await RecoverAsync(stoppingToken))
        {
            return;
        }

        var reconciledAt = DateTimeOffset.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<PreparedCopyProcessor>();
                if (DateTimeOffset.UtcNow - reconciledAt >= ReconcileInterval)
                {
                    await processor.ReconcileAsync(stoppingToken);
                    reconciledAt = DateTimeOffset.UtcNow;
                }

                worked = await processor.RunNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Preparing a copy failed; will retry.");
            }

            if (!worked && !await DelayAsync(IdleDelay, stoppingToken))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Gives back the claims a previous run left and reconciles once. Retried until it succeeds: the
    /// database may not be up yet when the host starts.
    /// </summary>
    private async Task<bool> RecoverAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<PreparedCopyProcessor>();
                await processor.ReleaseClaimsAsync(stoppingToken);
                var removed = await processor.ReconcileAsync(stoppingToken);
                if (removed > 0)
                {
                    logger.LogInformation("Removed {Count} prepared copies whose files left the library.", removed);
                }

                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not recover the prepared copies left by the last run; trying again.");
                if (!await DelayAsync(IdleDelay, stoppingToken))
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
