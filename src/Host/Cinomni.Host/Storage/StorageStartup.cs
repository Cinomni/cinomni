using Cinomni.Host.Health;

namespace Cinomni.Host.Storage;

/// <summary>What the Host does about storage before it serves: says when a drill is on, and reads the volumes once.</summary>
internal static class StorageStartup
{
    /// <summary>How long the first reading may hold up the start. A mount that does not answer in it is read later.</summary>
    public static readonly TimeSpan FirstReadingTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads every volume once before recovery runs. Until then the guard has nothing to answer from and
    /// lets everything through, so transfers would be handed back to the engine with their folder full
    /// or not mounted, and held again seconds later.
    /// </summary>
    public static async Task TakeFirstReadingAsync(IServiceProvider services, ILogger logger, TimeSpan? timeout = null)
    {
        var sampler = services.GetRequiredService<StorageSpaceSampler>();
        try
        {
            await sampler.RefreshAsync(services.GetRequiredService<TimeProvider>().GetUtcNow())
                .WaitAsync(timeout ?? FirstReadingTimeout);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "A storage folder did not answer in time at startup, which is how a network share that has gone "
                + "away behaves. The start goes on without knowing how much room there is.");
        }
    }

    public static void ReportSimulation(IServiceProvider services, ILogger logger)
    {
        var simulation = services.GetRequiredService<StorageSimulation>();

        if (simulation.Allowed)
        {
            logger.LogWarning(
                "Storage:AllowSimulation is true: free space may be simulated for a drill. This is a test tool; "
                + "turn it off on an installation that is in use.");
        }
        else if (simulation.ConfiguredButRefused)
        {
            logger.LogWarning(
                "Simulated free space is configured (Storage:SimulatedFreeBytes or Storage:SimulationFile) but "
                + "Storage:AllowSimulation is not true, so it is ignored and the real volumes are used.");
        }
    }
}
