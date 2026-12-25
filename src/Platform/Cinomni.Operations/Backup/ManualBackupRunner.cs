using Cinomni.Operations.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Operations.Backup;

/// <summary>
/// Runs a backup an administrator asked for, off the request and off the command worker.
/// <para>
/// A dump can take as long as <c>Backup:Timeout</c>, and the single command worker handles its batch one
/// message at a time, so a dump queued there would stall every other module's work behind it — see
/// <see cref="BackupHostedService"/>. This runs on a task of its own instead, with the same service, the
/// same advisory lock and the same journal as the scheduled worker, and an answer is returned to the
/// request at once.
/// </para>
/// <para>
/// One run at a time in this process, decided by a flag taken before anything is started, so two requests
/// arriving together cannot both begin. The advisory lock inside the service covers the other
/// processes: the scheduled worker, and an operator at the command line.
/// </para>
/// </summary>
public sealed class ManualBackupRunner(
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime? lifetime,
    ILogger<ManualBackupRunner> logger)
{
    private int _running;
    private Task _current = Task.CompletedTask;

    /// <summary>Whether a run this runner started is still going.</summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>Completes when the run in progress, if any, has ended. For shutdown and for tests.</summary>
    public Task WhenIdle => Volatile.Read(ref _current);

    /// <summary>
    /// Starts a run for <paramref name="actorId"/>, or returns <c>false</c> when one is already going.
    /// <paramref name="acceptFolder"/> says that they confirmed the backup folder as a new or emptied one.
    /// </summary>
    public bool TryStart(Guid actorId, bool acceptFolder = false)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return false;
        }

        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        Volatile.Write(ref _current, Task.Run(() => RunAsync(actorId, acceptFolder, stopping), CancellationToken.None));
        return true;
    }

    private async Task RunAsync(Guid actorId, bool acceptFolder, CancellationToken stopping)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<BackupService>();
            var administration = scope.ServiceProvider.GetRequiredService<BackupAdministration>();

            // Recorded first: the confirmation lifts a protection, whatever becomes of the run after it.
            if (acceptFolder)
            {
                await administration.RecordFolderAcceptedAsync(actorId, CancellationToken.None);
            }

            var outcome = await service.CreateAsync(BackupTrigger.Manual, stopping, actorId, acceptFolder);

            await administration.RecordManualRunAsync(actorId, outcome, CancellationToken.None);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Shutting down mid-dump. The journal row stays open and the next run closes it as interrupted.
        }
        catch (Exception failure)
        {
            // The service returns operational failures as results; anything here is a defect, and it must
            // not leave the flag set, or no manual backup could ever be taken again.
            logger.LogError(failure, "A manual backup ended unexpectedly.");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }
}
