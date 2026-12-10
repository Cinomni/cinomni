using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// Runs <see cref="UsenetPostProcessor"/> in a loop of its own: one step of one download at a time, so
/// one repair or one extraction runs at once, and none of them holds up the command queue every module
/// shares. Asks once, at start, which of par2, unar and lsar this server has.
/// </summary>
public sealed class UsenetPostProcessWorker(
    IServiceScopeFactory scopeFactory,
    IUsenetTools tools,
    ILogger<UsenetPostProcessWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await tools.DetectAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            bool worked;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                worked = await scope.ServiceProvider.GetRequiredService<UsenetPostProcessor>().ProcessNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Usually the database going away. The step is persisted, so it is simply tried again.
                logger.LogError(ex, "Finishing a Usenet download failed; it will be tried again.");
                worked = false;
            }

            if (!worked)
            {
                try
                {
                    await Task.Delay(IdleDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
