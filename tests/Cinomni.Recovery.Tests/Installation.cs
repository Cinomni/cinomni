using System.Collections.Concurrent;
using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Messaging;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Messaging;
using Cinomni.Downloads.Persistence;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Storage;
using Cinomni.Library.Persistence;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Cinomni.Recovery.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cinomni.Recovery.Tests;

/// <summary>A clock a test moves by hand, so an outage of a day costs nothing.</summary>
internal sealed class RecoveryClock : TimeProvider
{
    // Whole seconds, so a time written to PostgreSQL reads back equal.
    public DateTimeOffset Now { get; set; } =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The two disks an installation works between, as the storage guard sees them.</summary>
internal sealed class RecoveryDisks(RecoveryFileSystem files) : IStorageGuard
{
    private const long Floor = 1000;

    private readonly ConcurrentDictionary<StorageArea, string> _refusals = [];

    // A full library is one a file can only reach by being copied: a hard link would take no room.
    public void Fill(StorageArea area)
    {
        _refusals[area] = StorageReasons.BelowFloor;
        files.LinksFallBackToCopy |= area == StorageArea.Library;
    }

    public void MakeRoom(StorageArea area)
    {
        _refusals.TryRemove(area, out _);
        files.LinksFallBackToCopy &= area != StorageArea.Library;
    }

    public void Unmount(StorageArea area)
    {
        _refusals[area] = StorageReasons.Missing;
        files.Unmount(FolderOf(area));
    }

    public void Mount(StorageArea area)
    {
        _refusals.TryRemove(area, out _);
        files.Mount(FolderOf(area));
    }

    public StorageVerdict Check(StorageArea area, long neededBytes = 0) =>
        _refusals.TryGetValue(area, out var reason)
            ? new StorageVerdict(false, reason, reason == StorageReasons.Missing ? null : Floor / 2, Floor)
            : new StorageVerdict(true, StorageReasons.Ok, long.MaxValue / 2, Floor);

    private static string FolderOf(StorageArea area) =>
        area == StorageArea.Staging ? RecoveryHost.StagingPath : RecoveryHost.LibraryRoot;
}

/// <summary>One film somebody wants.</summary>
internal sealed record WantedFilm(Guid WorkId, Guid TargetId, string Title)
{
    /// <summary>The title as its releases write it, which is also how its file is called in the library.</summary>
    public string FileTitle => Title.Replace(' ', '.');
}

/// <summary>One release of it, and what its torrent leaves in the staging folder.</summary>
internal sealed record OfferedRelease(string Guid, string DownloadUrl, string TorrentName);

/// <summary>
/// A whole installation from the goal to the library, over one PostgreSQL database that survives its
/// restarts, with the world around it in a test's hands: the engine, both disks, the analyser and the
/// clock. Nothing runs by itself: a test lets time pass and says how much, and the scheduled jobs that
/// matter here run once per look, through the command queue like in the Host.
/// </summary>
internal sealed class Installation : IAsyncDisposable
{
    private readonly string _database;
    private int _releases;

    private Installation(string database)
    {
        _database = database;
        Disks = new RecoveryDisks(Fakes.FileSystem);
        Fakes.Configure = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.Replace(ServiceDescriptor.Singleton<IStorageGuard>(Disks));
            services.AddSingleton(SearchesDue);
            services.AddScoped<IEventHandler<AcquisitionSearchDue>, SearchDueRecorder>();
            services.AddSingleton(AttemptsFailed);
            services.AddScoped<IEventHandler<AcquisitionAttemptFailed>, AttemptFailedRecorder>();
        };
    }

    public RecoveryFakes Fakes { get; } = new();

    public RecoveryClock Clock { get; } = new();

    public RecoveryDisks Disks { get; }

    /// <summary>The searches the goals asked for, which Monitoring would turn into a sweep.</summary>
    public ConcurrentQueue<AcquisitionSearchDue> SearchesDue { get; } = [];

    /// <summary>The attempts that ended without content, which Decision would judge the release by.</summary>
    public ConcurrentBag<AcquisitionAttemptFailed> AttemptsFailed { get; } = [];

    public ServiceProvider Host { get; private set; } = null!;

    public RecoveryDriver Driver { get; private set; } = null!;

    public static async Task<Installation> CreateAsync(string database)
    {
        var installation = new Installation(database);
        installation.Use(await RecoveryHost.CreateAsync(database, installation.Fakes));
        return installation;
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    /// <summary>The process stops and starts again; the world around it goes on as it was.</summary>
    /// <param name="settle">Whether what the start queued is run too.</param>
    public async Task RestartAsync(bool settle = true)
    {
        Use(await RecoveryHost.RestartAsync(Host, _database, Fakes));
        if (settle)
        {
            await Driver.DrainAsync();
        }
    }

    private void Use(ServiceProvider host)
    {
        Host = host;
        Driver = new RecoveryDriver(host);
    }

    // -- arranging -------------------------------------------------------------------------------

    public async Task<WantedFilm> WantFilmAsync(string title)
    {
        var film = new WantedFilm(Fakes.Catalog.SeedMovie(title, 2020), Uuid7.New(), title);
        await InScopeAsync(services => services.GetRequiredService<IAcquisitionCommands>()
            .CreateIntentAsync(film.TargetId, film.WorkId, "All", film.WorkId));
        return film;
    }

    /// <summary>A release of a film, with content of its own that the engine will find and write.</summary>
    public OfferedRelease Offer(WantedFilm film)
    {
        var number = ++_releases;
        var name = $"{film.FileTitle}.2020.1080p.WEB-DL.v{number}";
        var release = new OfferedRelease($"release-{number}", $"magnet:?xt=urn:btih:release-{number}", name);
        Fakes.Engine.ScriptRelease(release.DownloadUrl, name);

        // The size is what tells one content from another in these fakes.
        var content = $"{RecoveryHost.StagingPath}/{name}";
        Fakes.FileSystem.SeedContent(content, new ImportFileEntry($"{content}/{name}.mkv", 3000 + number));
        return release;
    }

    /// <summary>Decision's answer to a search: this release, for this goal.</summary>
    public async Task ChooseAsync(WantedFilm film, OfferedRelease release)
    {
        await InScopeAsync(services => services.GetRequiredService<IAcquisitionCommands>().SelectCandidateAsync(
            Uuid7.New(), film.TargetId, release.Guid, release.DownloadUrl, [film.WorkId]));
        await Driver.DrainAsync();
    }

    public async Task<OfferedRelease> OfferAndChooseAsync(WantedFilm film)
    {
        var release = Offer(film);
        await ChooseAsync(film, release);
        return release;
    }

    // -- driving ---------------------------------------------------------------------------------

    public Task ReportAsync(OfferedRelease release, string state, double progress = 0.5) =>
        Driver.ApplyStatusAsync(Fakes.Engine.SnapshotFor(release.DownloadUrl, state) with { Progress = progress });

    /// <summary>The same, heard by the download module and nobody else yet: what it announces stays in the outbox.</summary>
    public Task ReportUnheardAsync(OfferedRelease release, string state, double progress) => InScopeAsync(services =>
        services.GetRequiredService<DownloadService>().ApplyStatusAsync(
            RecoveryTorrentEngine.InfoHashOf(release.DownloadUrl),
            Fakes.Engine.SnapshotFor(release.DownloadUrl, state) with { Progress = progress }));

    public Task FinishAsync(OfferedRelease release) =>
        Driver.ApplyStatusAsync(Fakes.Engine.SnapshotFor(release.DownloadUrl, "finished", isFinished: true));

    /// <summary>The engine cannot go on with it.</summary>
    public Task BreakAsync(OfferedRelease release, string error) =>
        Driver.ApplyStatusAsync(Fakes.Engine.SnapshotFor(release.DownloadUrl, "downloading", error: error));

    /// <summary>Lets time pass, a look at a time, and runs what is scheduled at each look.</summary>
    public async Task PassAsync(TimeSpan perLook, int looks = 1)
    {
        for (var look = 0; look < looks; look++)
        {
            Clock.Now += perLook;
            await QueueScheduledWorkAsync();
            await Driver.DrainAsync();
            await NoticeLostTransfersAsync();
            await Driver.DrainAsync();
        }
    }

    /// <summary>The status pump's part: a transfer the engine has nothing to say about is given back to it.</summary>
    private async Task NoticeLostTransfersAsync()
    {
        if (Fakes.Engine.Unreachable)
        {
            return;
        }

        DownloadState[] streamed =
            [DownloadState.Queued, DownloadState.ResolvingMetadata, DownloadState.Checking, DownloadState.Downloading];
        foreach (var task in (await Driver.DownloadTasksAsync())
            .Where(t => streamed.Contains(t.State) && t.InfoHash is not null && !Fakes.Engine.Holds(t.DownloadUrl)))
        {
            await InScopeAsync(services =>
                services.GetRequiredService<DownloadService>().RecoverLostAsync(task.InfoHash!));
        }
    }

    /// <summary>The jobs that keep a goal, a download and an import moving, each queued once.</summary>
    public async Task QueueScheduledWorkAsync()
    {
        await EnqueueAsync(new CheckStorageCommand());
        await EnqueueAsync(new RedriveDueImportsCommand());
        await EnqueueAsync(new SuperviseGoalsCommand());
        await EnqueueAsync(new SaveCheckpointsCommand());
    }

    public Task EnqueueAsync<T>(T command)
        where T : ICommand => InScopeAsync(services =>
            services.GetRequiredService<ICommandQueue>().EnqueueAsync(command, $"scheduled:{Uuid7.New()}"));

    // -- looking ---------------------------------------------------------------------------------

    public async Task<AcquisitionIntentDetail> GoalAsync(WantedFilm film) => await InScopeAsync(async services =>
    {
        var query = services.GetRequiredService<IAcquisitionQuery>();
        return (await query.GetAsync((await query.GetByTargetAsync(film.TargetId))!.Id.Value))!;
    });

    public Task<DownloadTask> DownloadOfAsync(OfferedRelease release) => InScopeAsync(services =>
        services.GetRequiredService<DownloadsDbContext>().Tasks.AsNoTracking().Include(t => t.History)
            .SingleAsync(t => t.DownloadUrl == release.DownloadUrl));

    public Task<ImportJob> ImportOfAsync(OfferedRelease release) => InScopeAsync(async services =>
    {
        var task = await services.GetRequiredService<DownloadsDbContext>().Tasks.AsNoTracking()
            .SingleAsync(t => t.DownloadUrl == release.DownloadUrl);
        return await services.GetRequiredService<ImportDbContext>().Jobs.AsNoTracking()
            .Include(j => j.Matches).Include(j => j.History)
            .SingleAsync(j => j.DownloadTaskId == task.Id);
    });

    /// <summary>What the library holds of a film.</summary>
    public Task<List<MediaAsset>> AssetsOfAsync(WantedFilm film) => InScopeAsync(services =>
        services.GetRequiredService<LibraryDbContext>().Assets.AsNoTracking()
            .Where(a => a.WorkId == film.WorkId).ToListAsync());

    public IReadOnlyList<string> LibraryFiles => Fakes.FileSystem.FilesUnder(RecoveryHost.LibraryRoot);

    /// <summary>
    /// Hands every command and every event of the installation's life to it again, as a queue that promises
    /// "at least once" is entitled to.
    /// </summary>
    public async Task DeliverEverythingAgainAsync()
    {
        await InScopeAsync(async services =>
        {
            var database = services.GetRequiredService<OperationsDbContext>().Database;
            Assert.NotEqual(0, await database.ExecuteSqlRawAsync(
                "UPDATE operations.command SET state = 'Queued', attempts = 0, run_after = NULL, error = NULL"));
            Assert.NotEqual(0, await database.ExecuteSqlRawAsync(
                "UPDATE operations.outbox SET published = false, attempts = 0, next_attempt_at = NULL"));
        });
        await Driver.DrainAsync();
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Host.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = Host.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private sealed class SearchDueRecorder(ConcurrentQueue<AcquisitionSearchDue> due) : IEventHandler<AcquisitionSearchDue>
    {
        public Task HandleAsync(AcquisitionSearchDue domainEvent, CancellationToken cancellationToken = default)
        {
            due.Enqueue(domainEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class AttemptFailedRecorder(ConcurrentBag<AcquisitionAttemptFailed> failed) : IEventHandler<AcquisitionAttemptFailed>
    {
        public Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default)
        {
            failed.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
