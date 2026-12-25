using Cinomni.Acquisition.Persistence;
using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Persistence;
using Cinomni.Downloads.Persistence;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Library.Persistence;
using Cinomni.Metadata.Contracts;
using Cinomni.Monitoring.Contracts;
using Cinomni.Monitoring.Messaging;
using Cinomni.Notifications.Persistence;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>What an administrator does with a library folder, and what can be read back afterwards.</summary>
internal static class LabActions
{
    public static async Task<Guid> AddFolderAsync(this LibraryLab lab, bool autoAdopt = false)
    {
        var added = await lab.WithAsync<LibraryRootService, Result<LibraryRoot>>(
            roots => roots.AddAsync("Films and series", lab.Media.Root, autoAdopt));
        Assert.True(added.IsSuccess, added.IsSuccess ? null : added.Error.Message);
        return added.Value.Id;
    }

    public static async Task<Guid> ManagedFolderAsync(this LibraryLab lab) =>
        await lab.WithAsync<ImportDbContext, Guid>(database => database.LibraryRoots
            .Where(root => root.Kind == LibraryRootKind.Managed).Select(root => root.Id).SingleAsync());

    public static async Task<Guid> RequestScanAsync(
        this LibraryLab lab, Guid rootId, LibraryScanTrigger trigger = LibraryScanTrigger.Manual)
    {
        var requested = await lab.WithAsync<LibraryScanService, Result<LibraryScan>>(
            scans => scans.RequestAsync(rootId, trigger, requestedBy: null));
        Assert.True(requested.IsSuccess, requested.IsSuccess ? null : requested.Error.Message);
        return requested.Value.Id;
    }

    /// <summary>Asks for a scan, lets it run to its end and everything it leads to, and returns how it ended.</summary>
    public static async Task<LibraryScan> ScanAsync(this LibraryLab lab, Guid rootId)
    {
        var id = await lab.RequestScanAsync(rootId);
        await lab.SettleAsync();
        return await lab.ScanOfAsync(id);
    }

    public static Task<LibraryScan> ScanOfAsync(this LibraryLab lab, Guid scanId) =>
        lab.WithAsync<ImportDbContext, LibraryScan>(database =>
            database.LibraryScans.AsNoTracking().SingleAsync(scan => scan.Id == scanId));

    /// <summary>What a scan left out, as the console reads it.</summary>
    public static Task<IReadOnlyList<LibraryScanSkip>> SkippedAsync(this LibraryLab lab, Guid scanId) =>
        lab.WithAsync<LibraryFolderQuery, IReadOnlyList<LibraryScanSkip>>(query => query.ListSkippedAsync(scanId));

    public static Task<List<LibraryFile>> FilesAsync(this LibraryLab lab, Guid rootId) =>
        lab.WithAsync<ImportDbContext, List<LibraryFile>>(database => database.LibraryFiles.AsNoTracking()
            .Where(file => file.RootId == rootId).OrderBy(file => file.RelativePath).ToListAsync());

    public static async Task<LibraryFile> FileAsync(this LibraryLab lab, string relativePath)
    {
        var key = LibraryFile.KeyOf(relativePath);
        var file = await lab.WithAsync<ImportDbContext, LibraryFile?>(database =>
            database.LibraryFiles.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.PathKey == key));
        Assert.True(file is not null, $"No library file is known at {relativePath}.");
        return file;
    }

    /// <summary>Accepts everything the scan is sure about, and waits for it to be in the library.</summary>
    public static async Task<LibraryActionResult> AdoptEverythingAsync(this LibraryLab lab, Guid rootId)
    {
        var adopted = await lab.WithAsync<LibraryFileActions, Result<LibraryActionResult>>(
            actions => actions.AdoptMatchedAsync(rootId));
        Assert.True(adopted.IsSuccess);
        await lab.SettleAsync();
        return adopted.Value;
    }

    /// <summary>Does one thing to the files at the paths given and lets it take effect.</summary>
    public static async Task<LibraryActionResult> ActAsync(
        this LibraryLab lab,
        Func<LibraryFileActions, IReadOnlyCollection<Guid>, Task<Result<LibraryActionResult>>> act,
        params string[] relativePaths)
    {
        var ids = new List<Guid>();
        foreach (var path in relativePaths)
        {
            ids.Add((await lab.FileAsync(path)).Id);
        }

        var result = await lab.WithAsync<LibraryFileActions, Result<LibraryActionResult>>(actions => act(actions, ids));
        Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.Message);
        await lab.SettleAsync();
        return result.Value;
    }

    /// <summary>
    /// A download of a title that has just finished: writes its file where the torrent engine would and
    /// lets the import take it from there. Returns the name it was downloaded under.
    /// </summary>
    public static async Task<string> FinishDownloadAsync(this LibraryLab lab, Guid workId, string name, int height = 1080)
    {
        var staging = new MediaTree(lab.PathOf("staging"));
        var path = staging.Video(name, height: height);
        await lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new ProcessCompletedDownloadCommand(Uuid7.New(), Uuid7.New(), Uuid7.New(), workId, workId, path, [workId]),
            idempotencyKey: $"process-completed-download:{name}"));
        await lab.SettleAsync();
        return name;
    }

    /// <summary>
    /// The same for episodes of a series: what was asked for, and what came. More than one file is a pack,
    /// a folder called <paramref name="release"/>.
    /// </summary>
    public static async Task FinishEpisodesAsync(
        this LibraryLab lab, Guid workId, IReadOnlyList<Guid> units, string release, params string[] files)
    {
        var staging = new MediaTree(lab.PathOf("staging"));
        foreach (var file in files)
        {
            staging.Video($"{release}/{file}");
        }

        var path = files.Length == 0 ? staging.Video(release) : staging.PathOf(release);
        await lab.WithAsync<ICommandQueue>(queue => queue.EnqueueAsync(
            new ProcessCompletedDownloadCommand(Uuid7.New(), Uuid7.New(), Uuid7.New(), workId, units[0], path, units),
            idempotencyKey: $"process-completed-download:{release}"));
        await lab.SettleAsync();
    }

    /// <summary>
    /// Writes down what an import is about to do to a file, as it does itself right before: for a test that
    /// then does it in its place and lets the process end there.
    /// </summary>
    public static async Task WriteDownAsync(this LibraryLab lab, string staged, FileOperationType type, string from, string to) =>
        await lab.WithAsync<ImportDbContext>(async database =>
        {
            var content = await lab.WithAsync<IImportFileSystem, FileContent>(async files => new FileContent(
                await files.ComputeFingerprintAsync(from), new DateTimeOffset(File.GetLastWriteTimeUtc(from), TimeSpan.Zero)));
            var job = await database.Jobs.AsNoTracking().OrderByDescending(job => job.CreatedAt).FirstAsync(job => job.SourcePath == staged);
            await new OperationsUnderWay(database).BeginAsync(job.Id, type, from, to, content, lab.Clock.GetUtcNow());
        });

    /// <summary>The administrator says that the configured folder is the library from now on.</summary>
    public static async Task ConfirmLibraryAsync(this LibraryLab lab)
    {
        await lab.WithAsync<LibraryRootService>(async roots => Assert.True((await roots.ConfirmManagedAsync(Uuid7.New())).IsSuccess));
        await lab.SettleAsync();
    }

    public static async Task<Guid> AddFilmAsync(this LibraryLab lab, string title, int year, string tmdbId) =>
        await lab.AddWorkAsync(catalog =>
            catalog.AddMovieAsync(title, year, [new ExternalId(MetadataProvider.Tmdb, tmdbId)], monitored: false));

    /// <summary>Adds a series with the episodes its provider knows.</summary>
    public static async Task<Guid> AddShowAsync(this LibraryLab lab, string title, int year, string tvdbId)
    {
        var workId = await lab.AddWorkAsync(catalog =>
            catalog.AddSeriesAsync(title, year, [new ExternalId(MetadataProvider.Tvdb, tvdbId)], monitored: false));
        await lab.WithAsync<IMetadataRefresh>(refresh => refresh.RefreshAsync(workId, lab.Shows.Name, tvdbId, MetadataMediaKind.Series));
        await lab.SettleAsync();
        return workId;
    }

    private static async Task<Guid> AddWorkAsync(this LibraryLab lab, Func<ICatalogCommands, Task<Result<WorkId>>> add)
    {
        var added = await lab.WithAsync(add);
        Assert.True(added.IsSuccess);
        await lab.SettleAsync();
        return added.Value.Value;
    }

    public static Task<List<Episode>> EpisodesAsync(this LibraryLab lab, Guid workId) =>
        lab.WithAsync<CatalogDbContext, List<Episode>>(database => database.Episodes.AsNoTracking()
            .Where(episode => episode.WorkId == workId)
            .OrderBy(episode => episode.SeasonNumber).ThenBy(episode => episode.Number)
            .ToListAsync());

    /// <summary>The file the library plays for a film or an episode, relative to Cinomni's own library, or null.</summary>
    public static async Task<string?> PlayedForAsync(this LibraryLab lab, Guid unitId)
    {
        var asset = (await lab.AssetsAsync()).SingleOrDefault(candidate =>
            candidate.State == MediaAssetState.Active && candidate.UnitLinks.Any(link => link.UnitId == unitId));
        return asset is null
            ? null
            : Path.GetRelativePath(lab.Managed.Root, asset.CurrentVersion!.FullPath).Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>What is in the recycle folder of Cinomni's own library.</summary>
    public static IReadOnlyList<string> SetAside(this LibraryLab lab) =>
        Directory.Exists(lab.Managed.PathOf(".recycle")) ? Directory.GetFiles(lab.Managed.PathOf(".recycle")) : [];

    /// <summary>
    /// The catalogue and the library say the same of every film and every episode: what is available has a
    /// file that is there, and what is missing a file is what the library still waits for.
    /// </summary>
    public static async Task AssertCatalogueAgreesWithLibraryAsync(this LibraryLab lab)
    {
        var assets = await lab.AssetsAsync();
        var played = UnitsOf(MediaAssetState.Active);
        var awaited = UnitsOf(MediaAssetState.Missing).Except(played).ToHashSet();
        Assert.All(
            assets.Where(asset => asset.State == MediaAssetState.Active),
            asset => Assert.True(File.Exists(asset.CurrentVersion!.FullPath), $"{asset.CurrentVersion.FullPath} plays and is not there."));

        var works = await lab.WorksAsync();
        foreach (var film in works.Where(work => work.Kind == WorkKind.Movie))
        {
            Assert.Equal(
                (film.Title, played.Contains(film.Id), awaited.Contains(film.Id)),
                (film.Title, film.HasAsset, film.MissingFileCount > 0));
        }

        foreach (var show in works.Where(work => work.Kind == WorkKind.Series))
        {
            var episodes = await lab.EpisodesAsync(show.Id);
            Assert.All(episodes, episode => Assert.Equal(
                (episode.Number, played.Contains(episode.Id), awaited.Contains(episode.Id)),
                (episode.Number, episode.HasAsset, episode.FileMissing)));
            Assert.Equal(episodes.Count(episode => episode.HasAsset), show.AvailableEpisodeCount);
        }

        HashSet<Guid> UnitsOf(MediaAssetState state) =>
            [.. assets.Where(asset => asset.State == state).SelectMany(asset => asset.UnitLinks).Select(link => link.UnitId)];
    }

    public static async Task RemoveWorkAsync(this LibraryLab lab, Guid workId, bool deleteFiles)
    {
        await lab.WithAsync<ICatalogCommands>(async catalog =>
            Assert.True((await catalog.RemoveWorkAsync(new WorkId(workId), deleteFiles)).IsSuccess));
        await lab.SettleAsync();
    }

    /// <summary>A film of the metadata provider that somebody adds to the catalogue without a file.</summary>
    public static async Task<Guid> AddFilmAsync(this LibraryLab lab, string tmdbId, string title, int year)
    {
        var added = await lab.WithAsync<ICatalogCommands, Result<WorkId>>(catalog =>
            catalog.AddMovieAsync(title, year, [new ExternalId(MetadataProvider.Tmdb, tmdbId)], monitored: false));
        Assert.True(added.IsSuccess);
        await lab.SettleAsync();
        return added.Value.Value;
    }

    /// <summary>
    /// Puts another video in the place of one, the way a person does: the old file goes and a new one comes.
    /// Written over it, it would change the download it shares its bytes with too.
    /// </summary>
    public static void ReplaceByHand(this MediaTree tree, string relativePath)
    {
        tree.Delete(relativePath);
        tree.Video(relativePath, seconds: 5400, height: 2160, content: "the household's own copy");
    }

    /// <summary>
    /// Lets a better version arrive under another name with the file it replaces left where it was, as
    /// versions of Cinomni did that did not move it to the recycle folder and wrote nothing about it.
    /// </summary>
    public static async Task ImportLeavingTheOldFileAsync(this LibraryLab lab, string old, Func<Task> import)
    {
        await import();
        var path = lab.Managed.PathOf(old);
        var moves = await lab.WithAsync<ImportDbContext, List<FileOperation>>(database => database.Operations.AsNoTracking()
            .Where(operation => operation.Type == FileOperationType.Recycle && operation.FromPath == path).ToListAsync());
        foreach (var move in moves)
        {
            File.Move(move.ToPath, path);
            await lab.WithAsync<ImportDbContext>(database => database.Operations
                .Where(operation => operation.ImportJobId == move.ImportJobId && operation.Seq == move.Seq).ExecuteDeleteAsync());
        }
    }

    /// <summary>The administrator asks Cinomni to look after a title from now on.</summary>
    public static async Task MonitorAsync(this LibraryLab lab, Guid workId)
    {
        await lab.WithAsync<IMonitoringCommands>(async monitoring => Assert.True(
            (await monitoring.ApplyMonitoringPolicyAsync(new WorkId(workId), MonitoringMode.All)).IsSuccess));
        await lab.SettleAsync();
    }

    /// <summary>The periodic look for what is wanted and not there, which is where a download would start.</summary>
    public static async Task SweepAsync(this LibraryLab lab)
    {
        await lab.WithAsync<ICommandHandler<EvaluateMissingCommand>>(async handler =>
            Assert.True((await handler.HandleAsync(new EvaluateMissingCommand())).IsSuccess));
        await lab.SettleAsync();
    }

    public static Task<List<MediaAsset>> AssetsAsync(this LibraryLab lab) =>
        lab.WithAsync<LibraryDbContext, List<MediaAsset>>(database => database.Assets.AsNoTracking()
            .Include(asset => asset.Versions).ThenInclude(version => version.Streams)
            .Include(asset => asset.TargetLinks)
            .Include(asset => asset.UnitLinks)
            .AsSplitQuery()
            .ToListAsync());

    public static async Task<MediaAsset> AssetAsync(this LibraryLab lab, Guid assetId) =>
        (await lab.AssetsAsync()).Single(asset => asset.Id == assetId);

    public static Task<List<Work>> WorksAsync(this LibraryLab lab) =>
        lab.WithAsync<CatalogDbContext, List<Work>>(database => database.Works.AsNoTracking().OrderBy(work => work.Title).ToListAsync());

    /// <summary>
    /// Adopting a library is a statement about files that exist. It may not search an indexer, start a
    /// download, fetch a subtitle, or tell the household about every title it had for years.
    /// </summary>
    /// <param name="lab">The installation.</param>
    /// <param name="goals">
    /// Goals the administrator opened by asking for a title. A goal is what a search would start from, so
    /// without somebody asking there is none.
    /// </param>
    public static async Task AssertNothingWasAcquiredAsync(this LibraryLab lab, int goals = 0)
    {
        Assert.Empty(lab.Outside.All);
        Assert.Equal(goals, await lab.WithAsync<AcquisitionDbContext, int>(database => database.Intents.CountAsync()));
        Assert.Equal(0, await lab.WithAsync<DownloadsDbContext, int>(database => database.Tasks.CountAsync()));
        Assert.Equal(0, await lab.WithAsync<NotificationsDbContext, int>(database => database.Notifications.CountAsync()));
        await lab.AssertNothingBrokeAsync();
    }

    /// <summary>
    /// Nobody looked for a release or downloaded one. Unlike <see cref="AssertNothingWasAcquiredAsync"/> it
    /// allows for subtitles, which every import looks for.
    /// </summary>
    public static async Task AssertNothingWasDownloadedAsync(this LibraryLab lab, int goals = 0)
    {
        Assert.DoesNotContain(lab.Outside.All, call => !call.StartsWith("ISubtitleProvider.", StringComparison.Ordinal));
        Assert.Equal(goals, await lab.WithAsync<AcquisitionDbContext, int>(database => database.Intents.CountAsync()));
        Assert.Equal(0, await lab.WithAsync<DownloadsDbContext, int>(database => database.Tasks.CountAsync()));
    }

    /// <summary>No command and no event ended in an error, which a passing state could otherwise hide.</summary>
    /// <param name="lab">The installation.</param>
    /// <param name="hasImported">
    /// A download was imported. Subtitles are searched for what Cinomni imports, and there is nobody here to ask.
    /// </param>
    public static async Task AssertNothingBrokeAsync(this LibraryLab lab, bool hasImported = false)
    {
        Assert.Empty(await lab.WithAsync<OperationsDbContext, List<string>>(database => database.Commands.AsNoTracking()
            .Where(command => command.Error != null && !(hasImported && command.CommandType == "subtitles.search")).Select(command => command.CommandType + ": " + command.Error).ToListAsync()));
        Assert.Empty(await lab.WithAsync<OperationsDbContext, List<string>>(database => database.Outbox.AsNoTracking()
            .Where(message => message.LastError != null).Select(message => message.EventType + ": " + message.LastError).ToListAsync()));
    }
}
