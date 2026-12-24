namespace Cinomni.Host.Storage;

/// <summary>Says at startup what the storage drill tool is doing, so it is never on without somebody being told.</summary>
internal static class StorageStartup
{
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
