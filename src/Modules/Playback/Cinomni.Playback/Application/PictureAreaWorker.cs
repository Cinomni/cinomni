using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>
/// Runs <see cref="PictureAreaProcessor"/> in the background, owned by this module, one file at a time.
/// <para>
/// Not on the shared command worker on purpose: that worker runs every module's commands one after
/// another, and sampling a file decodes video, so a season pack's files would hold imports, downloads and
/// notifications up behind them. The pending rows live in this module's schema, so the work survives a
/// restart exactly as a queued command would. A test host does not start hosted services and drives the
/// processor itself.
/// </para>
/// </summary>
public sealed class PictureAreaWorker(IServiceScopeFactory scopeFactory, ILogger<PictureAreaWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await PrepareAsync(stoppingToken))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                processed = await scope.ServiceProvider.GetRequiredService<PictureAreaProcessor>().ProcessNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Looking for black bars failed; will retry.");
            }

            if (!processed && !await DelayAsync(IdleDelay, stoppingToken))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Releases the claims a previous run left and asks for every file not yet looked at. Retried until it
    /// succeeds: the database may not be up yet when the host starts.
    /// </summary>
    private async Task<bool> PrepareAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<PictureAreaProcessor>();
                await processor.ReleaseClaimsAsync(stoppingToken);
                var requested = await processor.RequestMissingAsync(stoppingToken);
                if (requested > 0)
                {
                    logger.LogInformation("Looking for black bars in {Count} files not yet checked.", requested);
                }

                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not release the picture area claims left by the last run; trying again.");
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
