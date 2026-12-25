using Cinomni.Acquisition;
using Cinomni.Acquisition.Persistence;
using Cinomni.Catalog;
using Cinomni.Catalog.Persistence;
using Cinomni.Decision;
using Cinomni.Discovery;
using Cinomni.Discovery.Indexers;
using Cinomni.Downloads;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Import;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Library;
using Cinomni.Library.Persistence;
using Cinomni.Metadata;
using Cinomni.Metadata.Application;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;
using Cinomni.Monitoring;
using Cinomni.Notifications;
using Cinomni.Notifications.Delivery;
using Cinomni.Notifications.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Cinomni.Playback;
using Cinomni.Playback.Application;
using Cinomni.Playback.Encoding;
using Cinomni.ReleaseParsing;
using Cinomni.Subtitles;
using Cinomni.Subtitles.Application;
using Cinomni.Subtitles.Files;
using Cinomni.Subtitles.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// An installation with a library to adopt: every module between a file on the disk and the player, on a
/// real PostgreSQL database and a real folder, with only the outside world replaced. The titles come from
/// <see cref="Films"/> and <see cref="Shows"/>, the analyser is <see cref="Probe"/>, and whatever would
/// search, download, fetch a subtitle or notify somebody is refused and written down in
/// <see cref="Outside"/>.
/// <para>
/// Migrating every module takes seconds and no test here is about migrations, so one migrated database is
/// made for the whole run and each laboratory starts from a copy of it, which it drops at the end.
/// </para>
/// <para>
/// The background workers do not run here: <see cref="SettleAsync"/> does their work, and everything the
/// events and commands lead to, until there is nothing left to do.
/// </para>
/// </summary>
internal sealed class LibraryLab : IAsyncDisposable
{
    private const string TemplateDatabase = "cinomni_test_adoption_template";

    private static readonly Lazy<Task> Template = new(CreateTemplateAsync);

    private readonly string _database;
    private readonly string _directory;
    private readonly Action<LibraryFolderOptions>? _configure;
    private string _libraryRoot;
    private ServiceProvider _services = null!;

    private LibraryLab(string database, Action<LibraryFolderOptions>? configure)
    {
        _database = database;
        _configure = configure;
        _directory = Directory.CreateTempSubdirectory("cinomni-adoption-").FullName;
        Media = new MediaTree(Path.Combine(_directory, "media"));
        Managed = new MediaTree(Path.Combine(_directory, "library"));
        _libraryRoot = Managed.Root;
    }

    /// <summary>The folder somebody already had.</summary>
    public MediaTree Media { get; }

    /// <summary>The library Cinomni imports into, until <see cref="RestartAsync"/> is told another one.</summary>
    public MediaTree Managed { get; }

    /// <summary>After how many days the recycle folder is emptied by itself. Zero never does, as in a real installation.</summary>
    public int RecycleRetentionDays { get; set; }

    /// <summary>Called with the name and the arguments of every file operation, before it is carried out.</summary>
    public Action<string, object?[]>? BeforeFile { get; set; }

    public LabTitles Films { get; } = new("tmdb", MetadataMediaKind.Movie);

    public LabTitles Shows { get; } = new("tvdb", MetadataMediaKind.Series);

    public LabProbe Probe { get; } = new();

    public LabClock Clock { get; } = new();

    public OutsideCalls Outside { get; } = new();

    public string PathOf(string name) => Path.Combine(_directory, name);

    public static async Task<LibraryLab> OpenAsync(string database, Action<LibraryFolderOptions>? configure = null)
    {
        await Template.Value;
        await AdministerAsync($"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
        await AdministerAsync($"CREATE DATABASE {database} TEMPLATE {TemplateDatabase}");
        var lab = new LibraryLab(database, configure);
        lab._services = lab.Build();
        await lab.WithAsync<LibraryRootService>(roots => roots.EnsureManagedAsync());
        return lab;
    }

    /// <summary>Ends the process and starts another over the same database and the same disk.</summary>
    /// <param name="libraryRoot">What <c>Import:LibraryRoot</c> says from now on. Left out, what it said before.</param>
    public async Task RestartAsync(string? libraryRoot = null)
    {
        await _services.DisposeAsync();
        _libraryRoot = libraryRoot ?? _libraryRoot;
        _services = Build();
        await WithAsync<LibraryRootService>(roots => roots.EnsureManagedAsync());
        await _services.RecoverImportsAsync();
        await WithAsync<LibraryScanner>(scanner => scanner.ReleaseClaimsAsync());
    }

    /// <summary>A second process over the same database, with a library of its own configured.</summary>
    public ServiceProvider BuildAnother(string libraryRoot) => Build(libraryRoot);

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
        ReleaseConnections(_database);
        await AdministerAsync($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)");
    }

    // -- the application --------------------------------------------------------------------------

    public async Task<TResult> WithAsync<TService, TResult>(Func<TService, Task<TResult>> act)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task WithAsync<TService>(Func<TService, Task> act)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    /// <summary>One step of the scan worker.</summary>
    public Task<bool> ScanStepAsync(CancellationToken cancellationToken = default) =>
        WithAsync<LibraryScanner, bool>(scanner => scanner.ProcessNextAsync(cancellationToken));

    /// <summary>One step of the adoption worker.</summary>
    public async Task<bool> AdoptStepAsync() =>
        await WithAsync<LibraryRematch, bool>(rematch => rematch.ProcessNextAsync())
        || await WithAsync<LibraryAdopter, bool>(adopter => adopter.ProcessNextAsync());

    /// <summary>Delivers every event and runs every command, without the library folders' own workers.</summary>
    public async Task DrainAsync()
    {
        while (await WithAsync<CommandProcessor, int>(processor => processor.ProcessBatchAsync())
            + await WithAsync<OutboxRelay, int>(relay => relay.ProcessBatchAsync()) > 0)
        {
        }
    }

    /// <summary>Lets every worker run until none of them has anything to do at this moment.</summary>
    public async Task SettleAsync()
    {
        bool worked;
        do
        {
            worked = false;
            while (await ScanStepAsync())
            {
                worked = true;
            }

            while (await AdoptStepAsync())
            {
                worked = true;
                await DrainAsync();
            }

            await DrainAsync();
        }
        while (worked);
    }

    // -- composition ------------------------------------------------------------------------------

    private ServiceProvider Build() => Build(_libraryRoot);

    private ServiceProvider Build(string libraryRoot)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddOperations(ConnectionStringFor(_database));

        var folders = new LibraryFolderOptions { AdoptionBase = _directory };
        _configure?.Invoke(folders);
        services.AddSingleton(folders);

        services.AddCatalogModule();
        services.AddMetadataModule();
        services.AddMonitoringModule();
        services.AddDiscoveryModule();
        services.AddReleaseParsingModule();
        services.AddDecisionModule();
        services.AddAcquisitionModule();
        services.AddDownloadsModule();
        services.AddImportModule();
        services.AddLibraryModule();
        services.AddSubtitlesModule();
        services.AddPlaybackModule();
        services.AddNotificationsModule();

        var metadata = new MetadataOptions { Providers = [Films.Name, Shows.Name] };
        services.AddSingleton(metadata);
        services.AddLiveOptions<MetadataOptions>(_ => metadata);
        services.AddSingleton<IMetadataSource>(Films);
        services.AddSingleton<IMetadataSource>(Shows);

        // The videos here are a few hundred bytes long; the floors are for real ones.
        services.AddSingleton(new ImportOptions { LibraryRoot = libraryRoot, MinVideoBytes = 100, MinEpisodeBytes = 100 });
        services.AddSingleton(HookedFiles.With(this));
        services.AddSingleton<RecycleFolder>();
        services.AddLiveOptions(_ => new RecycleOptions { RetentionDays = RecycleRetentionDays });
        services.AddSingleton<IMediaProbe>(Probe);

        services.AddSingleton(new SubtitleOptions { ProviderCallInterval = TimeSpan.Zero });
        services.AddSingleton<ISubtitleFileStore, LocalSubtitleFileStore>();
        services.AddSingleton(new PlaybackOptions { TranscodeRoot = Path.Combine(_directory, "transcodes") });
        services.AddSingleton(new SidecarOptions { StagingPath = Path.Combine(_directory, "staging") });

        services.AddSingleton(Refusing<IIndexerClient>.With(Outside));
        services.AddSingleton(Refusing<ITorrentEngine>.With(Outside));
        services.AddSingleton(Refusing<ISubtitleProvider>.With(Outside));
        services.AddSingleton(Refusing<INotificationDispatcher>.With(Outside));
        services.AddSingleton(Refusing<IMediaEncoder>.With(Outside));
        return services.BuildServiceProvider();
    }

    private static string ConnectionStringFor(string database) =>
        $"Host=localhost;Port=5442;Database={database};Username=cinomni;Password=cinomni_dev";

    private static async Task AdministerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionStringFor("postgres") + ";Pooling=false");
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateTemplateAsync()
    {
        var lab = new LibraryLab(TemplateDatabase, configure: null);
        lab._services = lab.Build();
        await lab.MigrateAsync();
        await lab._services.DisposeAsync();
        Directory.Delete(lab._directory, recursive: true);

        // A database somebody is connected to cannot be copied.
        ReleaseConnections(TemplateDatabase);
    }

    /// <summary>Closes what the pool keeps open to a database, which outlives the services that used it.</summary>
    private static void ReleaseConnections(string database)
    {
        using var connection = new NpgsqlConnection(ConnectionStringFor(database));
        NpgsqlConnection.ClearPool(connection);
    }

    private async Task MigrateAsync()
    {
        await WithAsync<OperationsDbContext>(async database =>
        {
            await database.Database.EnsureDeletedAsync();
            await database.Database.MigrateAsync();
        });
        await _services.MigrateCatalogAsync();
        await _services.MigrateMetadataAsync();
        await _services.MigrateMonitoringAsync();
        await _services.MigrateDiscoveryAsync();
        await _services.MigrateReleaseParsingAsync();
        await _services.MigrateDecisionAsync();
        await _services.MigrateAcquisitionAsync();
        await _services.MigrateDownloadsAsync();
        await _services.MigrateImportAsync();
        await _services.MigrateLibraryAsync();
        await _services.MigrateSubtitlesAsync();
        await _services.MigratePlaybackAsync();
        await _services.MigrateNotificationsAsync();
    }
}
