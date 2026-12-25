using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Runs the scans of the library folders in the background, one at a time: two of them would only make
/// the same disk do both slowly. The queue is the rows themselves, so it survives a restart. A test host
/// does not start hosted services and drives <see cref="LibraryScanner"/> itself.
/// </summary>
public sealed class LibraryScanWorker(
    IServiceScopeFactory scopeFactory, LibraryWorkSignal signal, ILogger<LibraryScanWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often the library is looked at when nothing asks for it. The console says whether its disk is there,
    /// and has to notice both that it went and that it came back.
    /// </summary>
    private static readonly TimeSpan LibraryCheckInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var isPrepared = false;
        var isLibraryRecorded = false;
        var lastChecked = Stopwatch.GetTimestamp();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Retried until it succeeds: the database may not be up yet when the host starts.
                isPrepared = isPrepared || await PrepareAsync(stoppingToken);
                // And this for as long as the configured library is one Cinomni may not write to: removing the
                // adopted folder in its way is enough to go on, without another restart.
                isLibraryRecorded = isLibraryRecorded || await RecordLibraryAsync(stoppingToken);
                if (Stopwatch.GetElapsedTime(lastChecked) >= LibraryCheckInterval)
                {
                    await CheckLibraryAsync(stoppingToken);
                    lastChecked = Stopwatch.GetTimestamp();
                }

                if (await ProcessNextAsync(stoppingToken))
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
                logger.LogError(exception, "Scanning the library folders failed; will retry.");
            }

            try
            {
                await signal.WaitForScanAsync(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<bool> PrepareAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LibraryScanner>().ReleaseClaimsAsync(stoppingToken);
        return true;
    }

    private async Task<bool> RecordLibraryAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LibraryRootService>().EnsureManagedAsync(stoppingToken);
    }

    private async Task CheckLibraryAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReservedFolderCheck>().RefreshAsync(stoppingToken);
        await scope.ServiceProvider.GetRequiredService<IManagedLibrary>().FindProblemAsync(stoppingToken);
    }

    private async Task<bool> ProcessNextAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();

        // What somebody asked about single files first: it is a moment's work and a scan can be hours.
        return await scope.ServiceProvider.GetRequiredService<LibraryRematch>().ProcessNextAsync(stoppingToken)
            || await scope.ServiceProvider.GetRequiredService<LibraryScanner>().ProcessNextAsync(stoppingToken);
    }
}
