using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Adds accepted files to the library in the background, apart from the scans so that a long one does not
/// keep somebody waiting for a film they have just accepted. Everything it owes is in the rows, so it
/// survives a restart. A test host drives <see cref="LibraryAdopter"/> itself.
/// </summary>
public sealed class LibraryAdoptionWorker(
    IServiceScopeFactory scopeFactory, LibraryWorkSignal signal, ILogger<LibraryAdoptionWorker> logger) : BackgroundService
{
    /// <summary>
    /// Short, because a series' files wait here for its episodes to reach the catalogue, and nothing
    /// signals that.
    /// </summary>
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan FaultDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = IdleDelay;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<LibraryAdopter>().ProcessNextAsync(stoppingToken))
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Adopting library files failed; will retry.");
                delay = FaultDelay;
            }

            try
            {
                await signal.WaitForAdoptionAsync(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
