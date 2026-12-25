using Cinomni.Downloads.Engine;
using Cinomni.Host.Observability;
using Cinomni.Host.Operations;
using Cinomni.Host.Storage;
using Cinomni.Import.Application;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Application;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cinomni.Host.Health;

/// <summary>
/// Registers the readiness checks. Liveness registers nothing on purpose — see
/// <c>CinomniApi.MapCinomniEndpoints</c> for why the two probes must not share a dependency.
/// <para>
/// Each check resolves its subject from the options a module already bound, never from a second read of
/// configuration: a probe watching a different directory from the one Import actually writes to is
/// worse than no probe at all, and it is the kind of drift that only shows up when the disk is full.
/// </para>
/// </summary>
internal static class HealthRegistration
{
    /// <summary>Check names. Fixed words, never a path or an address — they reach an anonymous caller.</summary>
    public const string Postgres = "postgres";

    public const string Sidecar = "sidecar";

    public const string LibraryStorage = "library-storage";

    public const string TranscodeStorage = "transcode-storage";

    // Watched for the guard and the storage report, but with no readiness check of their own: whether
    // these roots are full is a reason to pause a write, not to take the node out of rotation.
    public const string StagingStorage = "staging-storage";

    public const string PreparedStorage = "prepared-storage";

    public const string BackupStorage = "backup-storage";

    /// <param name="services">The composition root's service collection, with every module registered.</param>
    /// <param name="options">Readiness budget and free-space floor, already validated.</param>
    public static IServiceCollection AddCinomniHealthChecks(
        this IServiceCollection services,
        ObservabilityOptions options)
    {
        // The two storage roots are read on a cadence this process owns, never on the request path — a
        // free-space syscall on a stale network mount blocks for ever and no token can interrupt it.
        //
        // The floor is a live setting that defaults to the configured readiness floor, so the probe and
        // the guard below always draw the line in the same place.
        services.AddSettingDefinition(StorageSettingDefinitions.MinFreeBytes);
        services.AddLiveOptions(StorageSettingDefinitions.Bind);
        services.AddSingleton(sp => new StorageSpaceSampler(
            WatchedRoots(sp, () => sp.GetRequiredService<ILiveOptions<StorageOptions>>().Current.MinFreeBytes),
            DateTimeOffset.UtcNow));
        services.AddHostedService<StorageSpaceSamplerHostedService>();

        // What a module asks before it writes. Replaces the always-allowed default the platform registers
        // for compositions that have nothing to watch.
        // What the diagnostic report and the setup checklist count, read from the modules' contracts.
        services.AddScoped<InstallationFacts>();
        services.AddSingleton<LibraryAssetCount>();
        services.AddSingleton<WritableProbe>();
        services.AddScoped<SetupChecklist>();
        services.AddScoped<DownloadEngineUse>();
        services.AddSingleton<StorageSimulation>();
        services.AddSingleton<StorageGuard>();

        // What Cinomni itself holds in each area, walked off the request path on a slow cadence.
        services.AddSingleton(sp => new StorageUsageService(
            sp.GetRequiredService<StorageSpaceSampler>(),
            sp.GetService<RecycleFolder>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<StorageUsageService>>()));
        services.AddHostedService<StorageUsageHostedService>();
        services.Replace(ServiceDescriptor.Singleton<IStorageGuard>(sp => sp.GetRequiredService<StorageGuard>()));

        // The probes are anonymous, so the dependency work behind them is bounded rather than repeated
        // per request — see ReadinessSnapshot.
        services.AddSingleton(sp => new ReadinessSnapshot(
            sp.GetRequiredService<HealthCheckService>(),
            ReadinessSnapshot.DefaultMaxAge));

        services.AddHealthChecks()
            // The one hard dependency: every module's schema is on this connection.
            .Add(new HealthCheckRegistration(
                Postgres,
                sp => new PostgresHealthCheck(sp.GetRequiredService<IServiceScopeFactory>(), options.ReadinessTimeout),
                HealthStatus.Unhealthy,
                [HealthResponse.ReadyTag]))
            .Add(new HealthCheckRegistration(
                Sidecar,
                sp => new SidecarHealthCheck(sp, options.ReadinessTimeout),
                HealthStatus.Degraded,
                [HealthResponse.ReadyTag]))
            // The two roots whose exhaustion breaks a feature silently: an import that lands nowhere and
            // a transcode that dies mid-session. Both read the sampler's last reading and nothing else.
            .Add(new HealthCheckRegistration(
                LibraryStorage,
                sp => new DiskSpaceHealthCheck(LibraryStorage, sp.GetRequiredService<StorageSpaceSampler>()),
                HealthStatus.Degraded,
                [HealthResponse.ReadyTag]))
            .Add(new HealthCheckRegistration(
                TranscodeStorage,
                sp => new DiskSpaceHealthCheck(TranscodeStorage, sp.GetRequiredService<StorageSpaceSampler>()),
                HealthStatus.Degraded,
                [HealthResponse.ReadyTag]));

        return services;
    }

    /// <summary>
    /// The roots this composition actually has. Resolved optionally, like the sidecar probe: they come
    /// from the production adapters, and a composition registered without them — the wiring tests, an
    /// installation that never imports — has no root to watch and must report nothing rather than a
    /// failure.
    /// </summary>
    private static string? StagingPath(IServiceProvider services) =>
        services.GetService<ImportOptions>()?.StagingRoot is { Length: > 0 } configured
            ? configured
            : services.GetService<SidecarOptions>()?.StagingPath;

    private static IEnumerable<StorageRoot> WatchedRoots(IServiceProvider services, Func<long> floor)
    {
        // Staging is the directory the download engine writes into and imports read from. Import carries
        // it whichever engine is in use, so it is the one place to ask.
        var candidates = new (string Name, StorageArea Area, string? Path)[]
        {
            (LibraryStorage, StorageArea.Library, services.GetService<ImportOptions>()?.LibraryRoot),
            (StagingStorage, StorageArea.Staging, StagingPath(services)),
            (TranscodeStorage, StorageArea.Transcodes, services.GetService<PlaybackOptions>()?.TranscodeRoot),
            (PreparedStorage, StorageArea.Prepared, services.GetService<PlaybackOptions>()?.PreparedRoot),
            (BackupStorage, StorageArea.Backups, services.GetService<BackupOptions>()?.Root),
        };

        return candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Path))
            .Select(candidate => new StorageRoot(candidate.Name, candidate.Path!, floor, candidate.Area));
    }
}
