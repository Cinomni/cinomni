using Cinomni.Acquisition.Contracts;
using Cinomni.Catalog.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.EventHandlers;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Messaging;
using Cinomni.Library.Contracts;
using Cinomni.Operations;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import;

/// <summary>
/// Registers the Import module: the recoverable job that lands a completed download into the
/// library — match by content, decide against specs, operate the file (hardlink/verify/rollback),
/// analyse with ffprobe, and register a media asset. Reacts to Downloads' <c>DownloadCompleted</c>
/// and closes the acquisition spine by emitting <c>ImportCompleted</c>/<c>ImportFailed</c>. Requires
/// the platform kernel. The filesystem and ffprobe adapters are registered separately
/// (<see cref="AddImportAdapters"/>) so tests can substitute in-memory fakes.
/// <para>
/// Two collaborators come from other modules and must be present in the container: Catalog's
/// <c>ICatalogQuery</c>/<c>ICatalogSeriesQuery</c> (resolving a landed file to its episode) and
/// ReleaseParsing's <c>IEpisodeNumberParser</c> (the platform's single numbering vocabulary). Downloads'
/// <c>IDownloadQuery</c> is used when it is there, to know whether a download serves more than one goal.
/// </para>
/// </summary>
public static class ImportModule
{
    /// <summary>
    /// How often waiting imports are looked over. As short as the shortest wait: each job's own time says
    /// when it is tried.
    /// </summary>
    public static readonly TimeSpan RedriveInterval = TimeSpan.FromMinutes(1);

    /// <summary>How long startup will spend queueing stranded jobs before serving anyway.</summary>
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(30);

    /// <summary>How long startup will wait for the disks to say whether the configured library may be written to.</summary>
    private static readonly TimeSpan LibraryBudget = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddImportModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<ImportDbContext>();

        MovieNamingOptions BindNaming(SettingsView view)
        {
            var raw = view.GetString(MovieNamingSettingDefinitions.Format);
            return new MovieNamingOptions
            {
                Format = Enum.TryParse<MovieNamingFormat>(raw, out var format) && Enum.IsDefined(format)
                    ? format
                    : MovieNamingFormat.ReleaseName,
            };
        }

        services.AddSettingsCheck([MovieNamingSettingDefinitions.Format], BindNaming, MovieNamingOptions.Check);
        services.AddLiveOptions(BindNaming);

        services.AddIntegrationEvent<ImportRequested>(ImportEventNames.ImportRequested);
        services.AddIntegrationEvent<ImportCompleted>(ImportEventNames.ImportCompleted);
        services.AddIntegrationEvent<ImportFailed>(ImportEventNames.ImportFailed);
        services.AddIntegrationEvent<MediaAvailable>(ImportEventNames.MediaAvailable);
        services.AddIntegrationEvent<MediaFileRelocated>(ImportEventNames.MediaFileRelocated);
        services.AddIntegrationEvent<ImportDiscarded>(ImportEventNames.ImportDiscarded);
        services.AddIntegrationEvent<LibraryFileAdopted>(LibraryFolderEventNames.LibraryFileAdopted);
        services.AddIntegrationEvent<LibraryFileReplaced>(LibraryFolderEventNames.LibraryFileReplaced);
        services.AddIntegrationEvent<LibraryFileMissing>(LibraryFolderEventNames.LibraryFileMissing);
        services.AddIntegrationEvent<LibraryFileForgotten>(LibraryFolderEventNames.LibraryFileForgotten);

        services.AddCommand<ProcessCompletedDownloadCommand>(ImportCommandNames.ProcessCompletedDownload, CommandRetryPolicy.Patient);
        services.AddCommand<RetryImportJobCommand>(ImportCommandNames.RetryImportJob, CommandRetryPolicy.Patient);
        services.AddCommand<RepairLibraryPathsCommand>(ImportCommandNames.RepairLibraryPaths);
        services.AddCommand<DeleteWorkFilesCommand>(ImportCommandNames.DeleteWorkFiles, CommandRetryPolicy.Patient);
        services.AddCommand<RecycleReplacedFilesCommand>(ImportCommandNames.RecycleReplacedFiles, CommandRetryPolicy.Patient);
        services.AddCommand<RedriveDueImportsCommand>(ImportCommandNames.RedriveDueImports);
        services.AddCommand<StandDownImportsCommand>(ImportCommandNames.StandDownImports);
        services.AddCommand<RetryImportByHandCommand>(ImportCommandNames.RetryImportByHand, CommandRetryPolicy.Patient);
        services.AddCommand<RematchImportCommand>(ImportCommandNames.RematchImport, CommandRetryPolicy.Patient);
        services.AddCommand<DiscardImportCommand>(ImportCommandNames.DiscardImport, CommandRetryPolicy.Patient);

        // The opt-in retention window of the recycle folder. The job runs daily and does nothing while
        // the window is zero, which is the default: nothing is deleted that nobody chose to delete.
        services.AddSettingDefinition(RecycleSettingDefinitions.RetentionDays);
        services.AddLiveOptions(RecycleSettingDefinitions.Bind);
        services.TryAddScoped<IAdminAudit, NullAdminAudit>();
        services.AddCommand<PurgeRecycleCommand>(ImportCommandNames.PurgeRecycle);
        services.AddScoped<ICommandHandler<PurgeRecycleCommand>, PurgeRecycleCommandHandler>();
        services.AddScheduledJob<PurgeRecycleCommand>("import.recycle-retention", ImportCommandNames.PurgeRecycle, TimeSpan.FromDays(1));

        services.AddScoped<ImportRecovery>();
        services.AddScoped<ImportSurroundings>();
        services.AddScoped<ImportGoals>();
        services.AddScoped<ImportActions>();
        services.AddScoped<RegisteredContent>();
        services.AddScoped<LibraryPathHolders>();
        services.AddScoped<ImportPolicy>();
        services.AddScoped<EpisodeFileParser>();
        services.AddScoped<TargetResolution>();
        services.AddScoped<LibraryOrganizer>();
        services.AddScoped<LibraryPathSanitizer>();
        services.AddScoped<LibraryPathRepair>();
        services.AddScoped<LandedFiles>();
        services.AddScoped<OperationsUnderWay>();
        services.AddScoped<InterruptedReplacements>();
        services.AddScoped<WorkFileRemoval>();
        services.AddScoped<ReplacedFiles>();
        services.AddScoped<ReleaseQualityReader>();
        services.AddScoped<IImportProcessor, ImportService>();
        services.AddScoped<IImportQuery, ImportJobQuery>();

        services.AddScoped<ICommandHandler<ProcessCompletedDownloadCommand>, ProcessCompletedDownloadCommandHandler>();
        services.AddScoped<ICommandHandler<RetryImportJobCommand>, RetryImportJobCommandHandler>();
        services.AddScoped<ICommandExhaustedHandler<ProcessCompletedDownloadCommand>, ProcessCompletedDownloadCommandHandler>();
        services.AddScoped<ICommandExhaustedHandler<RetryImportJobCommand>, RetryImportJobCommandHandler>();
        services.AddScoped<ICommandHandler<RepairLibraryPathsCommand>, RepairLibraryPathsCommandHandler>();
        services.AddScoped<ICommandHandler<DeleteWorkFilesCommand>, DeleteWorkFilesCommandHandler>();
        services.AddScoped<ICommandHandler<RecycleReplacedFilesCommand>, RecycleReplacedFilesCommandHandler>();

        services.AddScoped<ICommandHandler<RedriveDueImportsCommand>, RedriveDueImportsCommandHandler>();
        services.AddScoped<ICommandHandler<StandDownImportsCommand>, StandDownImportsCommandHandler>();
        services.AddScoped<ICommandHandler<RetryImportByHandCommand>, ImportActionCommandHandlers>();
        services.AddScoped<ICommandHandler<RematchImportCommand>, ImportActionCommandHandlers>();
        services.AddScoped<ICommandHandler<DiscardImportCommand>, ImportActionCommandHandlers>();
        services.AddScheduledJob<RedriveDueImportsCommand>(
            "import.redrive-due", ImportCommandNames.RedriveDueImports, RedriveInterval);

        // Consumes Downloads' DownloadCompleted → enqueue a ProcessCompletedDownload command.
        services.AddScoped<IEventHandler<DownloadCompleted>, DownloadCompletedHandler>();
        services.AddScoped<IEventHandler<WorkRemoved>, WorkRemovedHandler>();
        services.AddScoped<IEventHandler<MediaAssetRegistered>, MediaAssetRegisteredHandler>();
        services.AddScoped<IEventHandler<MediaAssetOvertaken>, MediaAssetOvertakenHandler>();

        // Consumes the ends of an acquisition attempt → stop the imports nobody waits for any more.
        services.AddScoped<IEventHandler<AcquisitionAttemptFailed>, AcquisitionEndedHandlers>();
        services.AddScoped<IEventHandler<AcquisitionSucceeded>, AcquisitionEndedHandlers>();
        services.AddScoped<IEventHandler<AcquisitionCancelled>, AcquisitionEndedHandlers>();

        AddLibraryFolders(services);
        return services;
    }

    /// <summary>
    /// The folders the library keeps track of: scanning them, adopting what is in them, and noticing what
    /// is not there any more. Scans and adoption each have a worker of their own, because both wait for
    /// disks and providers and the shared command worker runs everything else.
    /// </summary>
    private static void AddLibraryFolders(IServiceCollection services)
    {
        LibraryScanOptions BindScans(SettingsView view) =>
            new() { Interval = view.GetTimeSpan(LibraryScanSettingDefinitions.Interval) ?? TimeSpan.Zero };

        services.AddSettingsCheck([LibraryScanSettingDefinitions.Interval], BindScans, LibraryScanOptions.Check);
        services.AddLiveOptions(BindScans);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new LibraryFolderOptions());
        services.TryAddSingleton<IReservedFolders, ImportReservedFolders>();
        services.TryAddSingleton<ILibraryFileReader, LocalLibraryFileReader>();
        services.AddSingleton<LibraryFolderFilter>();
        services.AddSingleton<LibraryWorkSignal>();

        services.AddSingleton<ManagedLibraryStatus>();
        services.AddSingleton<ReservedFolderStatus>();
        services.AddScoped<ReservedFolderCheck>();
        services.AddScoped<ManagedLibrary>();
        services.AddScoped<IManagedLibrary>(provider => provider.GetRequiredService<ManagedLibrary>());
        services.AddScoped<IAdoptedFiles, AdoptedFiles>();
        services.AddScoped<LibraryRootRules>();
        services.AddScoped<LibraryRootService>();
        services.AddScoped<LibraryScanService>();
        services.AddScoped<LibraryFolderQuery>();
        services.AddScoped<LibraryFileActions>();

        services.AddScoped<LibraryNameReader>();
        services.AddScoped<LibraryMatcher>();
        services.AddScoped<LibraryIdentification>();
        services.AddScoped<LibraryRivals>();
        services.AddScoped<LibraryCopies>();
        services.AddScoped<LibraryFileEvents>();
        services.AddScoped<LibraryFileInspector>();

        services.AddScoped<LibraryScanner>();
        services.AddScoped<LibraryScanBatch>();
        services.AddScoped<LibraryFileOrigins>();
        services.AddScoped<LibraryMissingFiles>();
        services.AddScoped<LibraryRematch>();
        services.AddScoped<LibraryAdopter>();
        services.AddScoped<LibraryWorkLinks>();
        services.AddScoped<LibraryRootRemoval>();
        services.AddScoped<LibraryWorkRelease>();
        services.AddHostedService<LibraryScanWorker>();
        services.AddHostedService<LibraryAdoptionWorker>();

        services.AddCommand<EnqueueLibraryScansCommand>(ImportCommandNames.EnqueueLibraryScans);
        services.AddCommand<ReleaseWorkFilesCommand>(ImportCommandNames.ReleaseWorkFiles);
        services.AddScoped<ICommandHandler<EnqueueLibraryScansCommand>, EnqueueLibraryScansCommandHandler>();
        services.AddScoped<ICommandHandler<ReleaseWorkFilesCommand>, ReleaseWorkFilesCommandHandler>();

        // Asks far more often than a scan is due, so that the interval stays a setting that can change
        // while the application runs: a scheduled job's own is fixed when it starts.
        services.AddScheduledJob<EnqueueLibraryScansCommand>(
            "import.library-scans", ImportCommandNames.EnqueueLibraryScans, LibraryScanOptions.Tick);
    }

    /// <summary>
    /// Registers the production filesystem and ffprobe adapters. Tests skip this and register their
    /// own <see cref="IImportFileSystem"/>/<see cref="IMediaProbe"/> fakes, plus the options.
    /// </summary>
    public static IServiceCollection AddImportAdapters(
        this IServiceCollection services,
        Action<ImportOptions>? configureImport = null,
        Action<FfprobeOptions>? configureFfprobe = null,
        Action<LibraryFolderOptions>? configureFolders = null)
    {
        var importOptions = new ImportOptions();
        configureImport?.Invoke(importOptions);
        services.AddSingleton(importOptions);

        var ffprobeOptions = new FfprobeOptions();
        configureFfprobe?.Invoke(ffprobeOptions);
        services.AddSingleton(ffprobeOptions);

        var folderOptions = new LibraryFolderOptions();
        configureFolders?.Invoke(folderOptions);
        folderOptions.Validate();
        services.Replace(ServiceDescriptor.Singleton(folderOptions));

        services.AddSingleton<IImportFileSystem, LocalImportFileSystem>();

        // The recycle folder is read and emptied by an administrator and, when they opted in, by a daily
        // job. It needs the library root, so it comes with the adapters that carry the options.
        services.AddSingleton(sp => new RecycleFolder(
            importOptions,
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<RecycleFolder>>()));
        services.AddSingleton<IMediaProbe, FfprobeMediaProbe>();
        return services;
    }

    /// <summary>Applies pending migrations for the import schema (idempotent).</summary>
    public static async Task MigrateImportAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        await dbContext.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>
    /// Whether the start may touch the configured library: true unless it shares its folder with an adopted
    /// one, is not the library that is on record, or nobody could say in time. Asked before the first check that
    /// writes a file there, and so before anything is migrated. It also finds out which of the other folders
    /// Cinomni writes in are in an adopted one.
    /// </summary>
    public static Task<bool> IsLibraryClearAsync(this IServiceProvider services) => AskAboutLibraryAsync(
        services,
        async scope =>
        {
            if (scope.GetService<ManagedLibrary>() is not { } library)
            {
                return true;
            }

            await scope.GetRequiredService<ReservedFolderCheck>().RefreshAsync();
            return await library.IsClearAsync();
        });

    /// <summary>
    /// Makes the configured library the one on record, before recovery and the workers look for it. One that
    /// Cinomni may not write to is not recorded and does not stop the start: everything else works, the
    /// console says what to do, and <see cref="LibraryScanWorker"/> goes on trying.
    /// </summary>
    public static Task RecordLibraryAsync(this IServiceProvider services) => AskAboutLibraryAsync(
        services,
        async scope =>
        {
            await scope.GetRequiredService<ReservedFolderCheck>().RefreshAsync();
            return await scope.GetRequiredService<LibraryRootService>().EnsureManagedAsync();
        });

    /// <summary>
    /// Bounded, because comparing folders follows links on disks that can have gone away, and one of those
    /// does not answer. On a thread of its own for the same reason: it blocks instead of waiting.
    /// </summary>
    private static async Task<bool> AskAboutLibraryAsync(IServiceProvider services, Func<IServiceProvider, Task<bool>> ask)
    {
        try
        {
            return await Task.Run(async () =>
            {
                await using var scope = services.CreateAsyncScope();
                return await ask(scope.ServiceProvider);
            }).WaitAsync(LibraryBudget);
        }
        catch (Exception exception)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ImportModule)).LogWarning(
                exception, "The configured library could not be compared with the library folders at startup; it is tried again.");
            return false;
        }
    }

    /// <summary>
    /// Startup recovery: queues a re-drive for every import job a crash left in <c>Pending</c>
    /// (see <see cref="ImportRecovery"/>). Idempotent, and cheap — it queues commands, it does not
    /// touch the filesystem.
    /// <para>
    /// It cannot stop the installation from starting. A failure here means some downloads stay
    /// un-imported until the next start, which is exactly the state recovery found them in; refusing
    /// to serve the library over it would be a strictly worse outcome. The same reasoning bounds it in
    /// time: whatever is not queued inside <see cref="RecoveryBudget"/> — a database under load, a
    /// lock on <c>import.import_jobs</c> — waits for the next start rather than holding the boot open.
    /// </para>
    /// </summary>
    public static async Task RecoverImportsAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ImportModule));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RecoveryBudget);

        try
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ImportRecovery>().RecoverAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Import recovery ran out of its {Budget} budget; the jobs it did not reach are unchanged "
                + "and are queued on the next start.",
                RecoveryBudget);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Import recovery failed; pending jobs were left for the next start.");
        }
    }
}
