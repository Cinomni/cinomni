using System.Collections.Concurrent;
using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cinomni.Import.Tests;

/// <summary>One completed download with the goal it was for.</summary>
internal sealed record ArrivedDownload(Guid DownloadTaskId, Guid IntentId, Guid AttemptId, Guid WorkId, Guid TargetId, string ContentPath);

/// <summary>
/// The import spine over a real PostgreSQL database with everything outside it in a test's hands: the
/// files, the analyser, both disks and the clock. The queue and the outbox are drained by hand, so a test
/// says when each thing happens.
/// </summary>
internal sealed class ImportScenario : IAsyncDisposable
{
    public const string StagingRoot = "/data/staging";
    public const string LibraryRoot = "/data/test-library";
    public const long FileSize = 2000;

    private ImportScenario()
    {
    }

    public FakeImportFileSystem Files { get; } = new();

    public FakeMediaProbe Probe { get; } = new();

    public FakeCatalogSeriesQuery Catalog { get; } = new();

    public SwitchableStorageGuard Storage { get; } = new();

    public MutableClock Clock { get; } = new();

    public ServiceProvider Provider { get; private set; } = null!;

    private readonly Published _published = new();

    /// <summary>Every event the modules published, in the order it was relayed.</summary>
    public IReadOnlyList<T> Events<T>()
        where T : IDomainEvent => [.. _published.All.OfType<T>()];

    public static async Task<ImportScenario> CreateAsync(string database, Action<IServiceCollection>? configure = null)
    {
        var scenario = new ImportScenario();
        scenario.Provider = await ImportTestHost.CreateAsync(database, scenario.Files, scenario.Probe, services =>
        {
            services.AddSingleton(new ImportOptions
            {
                LibraryRoot = LibraryRoot,
                StagingRoot = StagingRoot,
                MinVideoBytes = 100,
                MinEpisodeBytes = 100,
            });
            services.Replace(ServiceDescriptor.Singleton<IStorageGuard>(scenario.Storage));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(scenario.Clock));
            services.AddSingleton(scenario._published);
            services.AddScoped<IEventHandler<ImportCompleted>, Recorder<ImportCompleted>>();
            services.AddScoped<IEventHandler<ImportFailed>, Recorder<ImportFailed>>();
            services.AddScoped<IEventHandler<ImportDiscarded>, Recorder<ImportDiscarded>>();
            services.AddScoped<IEventHandler<MediaAvailable>, Recorder<MediaAvailable>>();
            configure?.Invoke(services);
        }, scenario.Catalog);
        return scenario;
    }

    public ValueTask DisposeAsync() => Provider.DisposeAsync();

    // -- arranging -------------------------------------------------------------------------------

    /// <summary>A film with a goal whose download has just finished and left one file.</summary>
    public async Task<ArrivedDownload> FilmArrivesAsync(string name = "Movie.2024", string? fingerprint = null)
    {
        var download = await GoalAsync(Catalog.SeedMovie(name.Replace('.', ' ')), $"{StagingRoot}/{name}");
        var path = $"{download.ContentPath}/{name}.1080p.mkv";
        Files.SeedContent(download.ContentPath, new ImportFileEntry(path, FileSize));
        if (fingerprint is not null)
        {
            Files.SetFingerprint(path, fingerprint);
        }

        return download;
    }

    /// <summary>The goal for a work, taken as far as waiting for its import.</summary>
    public async Task<ArrivedDownload> GoalAsync(Guid workId, string contentPath)
    {
        var targetId = Uuid7.New();
        var intentId = await InScopeAsync(async services =>
        {
            var commands = services.GetRequiredService<IAcquisitionCommands>();
            var id = await commands.CreateIntentAsync(targetId, workId, "All");
            await commands.SelectCandidateAsync(Uuid7.New(), targetId, $"guid-{targetId}", "magnet:?xt=urn:btih:g1");
            return id.Value;
        });
        var attemptId = (await GoalDetailAsync(targetId)).Attempts.Single().Id.Value;
        await InScopeAsync(services => services.GetRequiredService<IAcquisitionCommands>().MarkDownloadCompletedAsync(intentId));
        return new ArrivedDownload(Uuid7.New(), intentId, attemptId, workId, targetId, contentPath);
    }

    public DownloadCompleted Completed(ArrivedDownload download, IReadOnlyList<Guid>? units = null) => new(
        download.DownloadTaskId, download.IntentId, download.AttemptId, download.WorkId, download.TargetId,
        "infohash", download.ContentPath, UnitIds: units);

    // -- driving ---------------------------------------------------------------------------------

    /// <summary>The download finishes, and everything that follows by itself does.</summary>
    public async Task FinishAsync(ArrivedDownload download, IReadOnlyList<Guid>? units = null)
    {
        await DeliverAsync(Completed(download, units));
        await DrainAsync();
    }

    /// <summary>Hands an event to everybody who listens for it, as the relay does.</summary>
    public Task DeliverAsync<T>(T domainEvent)
        where T : IDomainEvent => InScopeAsync(async services =>
        {
            foreach (var handler in services.GetServices<IEventHandler<T>>())
            {
                await handler.HandleAsync(domainEvent);
            }
        });

    public Task EnqueueAsync<T>(T command)
        where T : ICommand => InScopeAsync(services =>
            services.GetRequiredService<ICommandQueue>().EnqueueAsync(command, $"test:{Guid.NewGuid()}"));

    /// <summary>Lets time pass and runs the scheduled round that looks for due imports, then all it caused.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        Clock.Now += time;
        await RunScheduledRoundAsync();
    }

    public async Task RunScheduledRoundAsync()
    {
        await EnqueueAsync(new RedriveDueImportsCommand());
        await DrainAsync();
    }

    public async Task<Result> AskAsync(Func<ImportActions, Task<Result>> action) =>
        await InScopeAsync(services => action(services.GetRequiredService<ImportActions>()));

    public async Task DrainAsync()
    {
        while (await RunCommandsAsync() + await RelayAsync() > 0)
        {
        }
    }

    public Task<int> RunCommandsAsync() => InScopeAsync(async services =>
    {
        var processor = services.GetRequiredService<CommandProcessor>();
        var total = 0;
        int processed;
        while ((processed = await processor.ProcessBatchAsync()) > 0)
        {
            total += processed;
        }

        return total;
    });

    public Task<int> RelayAsync() => InScopeAsync(async services =>
    {
        var relay = services.GetRequiredService<OutboxRelay>();
        var total = 0;
        int relayed;
        while ((relayed = await relay.ProcessBatchAsync()) > 0)
        {
            total += relayed;
        }

        return total;
    });

    // -- looking ---------------------------------------------------------------------------------

    public Task<ImportJob> JobAsync(ArrivedDownload download) => InScopeAsync(services =>
        services.GetRequiredService<ImportDbContext>().Jobs
            .AsNoTracking()
            .Include(j => j.Matches)
            .Include(j => j.Operations)
            .Include(j => j.History.OrderBy(h => h.Seq))
            .AsSplitQuery()
            .SingleAsync(j => j.DownloadTaskId == download.DownloadTaskId));

    public Task<ImportJobSummary> SummaryAsync(ArrivedDownload download) => InScopeAsync(async services =>
        (await services.GetRequiredService<IImportQuery>().ListAsync())
            .Single(j => j.DownloadTaskId == download.DownloadTaskId));

    public async Task<AcquisitionIntentDetail> GoalDetailAsync(Guid targetId) => await InScopeAsync(async services =>
    {
        var query = services.GetRequiredService<IAcquisitionQuery>();
        return (await query.GetAsync((await query.GetByTargetAsync(targetId))!.Id.Value))!;
    });

    public async Task<IntentState> GoalStateAsync(ArrivedDownload download) =>
        (await GoalDetailAsync(download.TargetId)).Intent.State;

    public Task<List<AdminAuditRecord>> AuditAsync() => InScopeAsync(services =>
        services.GetRequiredService<OperationsDbContext>().AdminAudit.AsNoTracking().OrderBy(a => a.Id).ToListAsync());

    public Task<int> CommandsAsync(string name) => InScopeAsync(services =>
        services.GetRequiredService<OperationsDbContext>().Commands.CountAsync(c => c.CommandType == name));

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Provider.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = Provider.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private sealed class Published
    {
        public ConcurrentQueue<IDomainEvent> All { get; } = [];
    }

    private sealed class Recorder<T>(Published published) : IEventHandler<T>
        where T : IDomainEvent
    {
        public Task HandleAsync(T domainEvent, CancellationToken cancellationToken = default)
        {
            published.All.Enqueue(domainEvent);
            return Task.CompletedTask;
        }
    }
}
