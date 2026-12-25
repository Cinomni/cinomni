using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// Deleting the library files of a work an administrator removed together with its files. It deletes in a
/// working library, so what matters most is what it refuses: anything outside the library root, what holds
/// something else than an import put there, and what belongs to another title by now.
/// </summary>
public sealed class WorkFileRemovalTests : IAsyncLifetime
{
    private static readonly string LibraryRoot = Path.GetFullPath("/data/removal-library");
    private static readonly Guid WorkId = Guid.NewGuid();
    private static readonly string Film = Under("Film (2013)", "Film (2013).mkv");

    private readonly FakeImportFileSystem _files = new();
    private readonly FakeLibrary _library = new();
    private readonly HashSet<string> _hidden = [];
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() => _provider = await ImportTestHost.CreateAsync(
        "cinomni_test_import_removal",
        _files,
        new FakeMediaProbe(),
        services =>
        {
            services.AddSingleton(new ImportOptions { LibraryRoot = LibraryRoot });
            services.AddSingleton<ILibraryQuery>(_library);
            services.AddSingleton<ILibraryFileReader>(new FakeReader(_files, _hidden));
        });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    private static string Under(params string[] segments) => Path.Combine([LibraryRoot, .. segments]);

    [Fact]
    public async Task Every_live_file_of_the_work_is_deleted()
    {
        await LandAsync(MediaAssetState.Removed, Film);

        var result = await RemoveAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal([Film], _files.Deleted);
    }

    [Fact]
    public async Task A_path_outside_the_library_root_is_never_deleted()
    {
        await LandAsync(MediaAssetState.Active, Path.GetFullPath("/etc/passwd"));
        await LandAsync(MediaAssetState.Active, Under("..", "elsewhere", "file.mkv"));

        var result = await RemoveAsync();

        // They are there, and somebody has to be told that they still are.
        Assert.Equal(ImportReasons.FileOperationFailed, result.Error.Code);
        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task An_upgraded_away_asset_is_left_alone()
    {
        // The copy it named is in the recycle folder, and nothing is left at the path.
        _library.Assets.Add(Asset(MediaAssetState.Upgraded, Film));

        var result = await RemoveAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task A_file_an_upgrade_left_under_another_name_is_deleted()
    {
        var better = Under("Film (2013) 2160p", "Film (2013) 2160p.mkv");
        await LandAsync(MediaAssetState.Upgraded, Film);
        await LandAsync(MediaAssetState.Removed, better);

        await RemoveAsync();

        Assert.Equal([better, Film], _files.Deleted.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_work_with_no_assets_deletes_nothing()
    {
        await RemoveAsync();

        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task A_file_cinomni_did_not_put_there_is_never_deleted()
    {
        // One the library records as adopted, one it wrongly believes Import landed, and one it did.
        var recorded = Under("Film (2013)", "by hand.mkv");
        var mistaken = Under("Film (2013)", "also by hand.mkv");
        await LandAsync(MediaAssetState.Removed, recorded, MediaFileOrigin.Adopted);
        await LandAsync(MediaAssetState.Removed, mistaken);
        await LandAsync(MediaAssetState.Removed, Film);

        await RemoveAsync(adopted: mistaken);

        Assert.Equal([Film], _files.Deleted);
    }

    [Fact]
    public async Task Nothing_is_deleted_while_the_library_may_not_be_written_to_and_it_is_still_owed()
    {
        await LandAsync(MediaAssetState.Removed, Film);

        var result = await RemoveAsync(isConflicting: true);

        // A failure, so that the command is tried again instead of being taken for done.
        Assert.Equal(ImportReasons.LibraryConflict, result.Error.Code);
        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task A_library_that_is_away_is_not_one_without_the_files()
    {
        await LandAsync(MediaAssetState.Removed, Film);
        _files.EmptyRoots.Add(LibraryRoot);
        Assert.Equal(ImportReasons.LibraryNotRecognised, (await RemoveAsync(isAway: true)).Error.Code);

        _files.EmptyRoots.Clear();

        Assert.True((await RemoveAsync()).IsSuccess);
        Assert.Equal([Film], _files.Deleted);
    }

    [Fact]
    public async Task A_file_that_cannot_be_deleted_is_still_owed_and_keeps_no_other_from_going()
    {
        var other = Under("Film (2013)", "Film (2013) extended.mkv");
        await LandAsync(MediaAssetState.Removed, Film);
        await LandAsync(MediaAssetState.Removed, other);
        _files.Undeletable.Add(Film);

        var result = await RemoveAsync();

        Assert.Equal(ImportReasons.FileOperationFailed, result.Error.Code);
        Assert.StartsWith("1 of the 2 files", result.Error.Message, StringComparison.Ordinal);
        Assert.Equal([other], _files.Deleted);

        _files.Undeletable.Clear();
        Assert.True((await RemoveAsync()).IsSuccess);
        Assert.Equal([other, Film], _files.Deleted);
    }

    [Fact]
    public async Task A_file_that_cannot_be_looked_at_is_not_gone()
    {
        await LandAsync(MediaAssetState.Removed, Film);
        _hidden.Add(Film);

        var result = await RemoveAsync();

        Assert.Equal(ImportReasons.FileOperationFailed, result.Error.Code);
        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task What_took_the_place_of_the_imported_file_is_not_deleted()
    {
        await LandAsync(MediaAssetState.Removed, Film);
        _files.SeedFile(Film, 9_999, "another film");

        var result = await RemoveAsync();

        Assert.True(result.IsSuccess);
        Assert.Empty(_files.Deleted);
    }

    [Theory]
    [InlineData(MediaAssetState.Active)]
    [InlineData(MediaAssetState.Missing)]
    [InlineData(MediaAssetState.Removed)]
    public async Task A_file_the_library_has_for_another_title_since_is_not_deleted(MediaAssetState state)
    {
        await LandAsync(MediaAssetState.Removed, Film);
        _library.Assets.Insert(0, Asset(state, Film, workId: Guid.NewGuid()));

        await RemoveAsync();

        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task What_another_title_landed_there_counts_before_the_library_has_heard_of_it()
    {
        await LandAsync(MediaAssetState.Removed, Film);
        await RecordLandingAsync(Guid.NewGuid(), Film, "fp-of-another-film");
        _files.SeedFile(Film, 9_999, "fp-of-another-film");

        await RemoveAsync();

        Assert.Empty(_files.Deleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_an_import_landed_there_and_was_cut_short_goes_only_if_it_had_said_what_it_was_about_to_do(bool isWrittenDown)
    {
        const string download = "/data/staging/Film.2013.2160p.mkv";
        await LandAsync(MediaAssetState.Removed, Film);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = NewJob(WorkId, download);
            database.Jobs.Add(job);
            await database.SaveChangesAsync();
            if (isWrittenDown)
            {
                await scope.ServiceProvider.GetRequiredService<OperationsUnderWay>().BeginAsync(
                    job.Id, FileOperationType.Hardlink, download, Film,
                    new FileContent("the better copy", FakeImportFileSystem.LongAgo), DateTimeOffset.UnixEpoch);
            }
        }

        // The same content is in the downloads folder either way, and proves nothing: anybody can have linked it.
        _files.SeedFile(download, 9_999, "the better copy");
        _files.SeedFile(Film, 9_999, "the better copy");

        await RemoveAsync();

        Assert.Equal(isWrittenDown ? [Film] : [], _files.Deleted);
    }

    [Theory]
    [InlineData("no import on record")]
    [InlineData("other content")]
    [InlineData("the same beginning, written at another time")]
    public async Task A_file_nothing_proves_to_be_an_import_stays_and_the_console_says_why(string what)
    {
        if (what == "no import on record")
        {
            _files.SeedFile(Film, 1_000, "whatever a scan read last");
            _library.Assets.Add(Asset(MediaAssetState.Removed, Film));
        }
        else
        {
            await LandAsync(MediaAssetState.Removed, Film);
            _files.SeedFile(
                Film, 1_000, what == "other content" ? "another film" : $"fp-{Film}", FakeImportFileSystem.LongAgo.AddDays(400));
        }

        Assert.True((await RemoveAsync()).IsSuccess);

        Assert.Empty(_files.Deleted);
        await using var scope = _provider.CreateAsyncScope();
        var file = Assert.Single(await scope.ServiceProvider.GetRequiredService<ImportDbContext>().LibraryFiles.ToListAsync());
        Assert.Equal(
            (LibraryFileState.Ignored, LibraryReasons.KeptWithoutProof, LibraryFileOrigin.Adopted), (file.State, file.Reason, file.Origin));
        Assert.Equal("Film (2013)/Film (2013).mkv", file.RelativePath);
        Assert.Equal(WorkFileRemoval.KeptDetail, file.Detail);
        var entry = Assert.Single(await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().AdminAudit.ToListAsync());
        Assert.Equal(("library.files_kept", WorkId.ToString()), (entry.Action, entry.SubjectId));

        // Asked again, it is on record as the household's, and there is nothing new to say.
        Assert.True((await RemoveAsync()).IsSuccess);
        Assert.Empty(_files.Deleted);
    }

    [Fact]
    public async Task A_file_that_is_swapped_while_it_is_looked_at_is_not_deleted()
    {
        await LandAsync(MediaAssetState.Removed, Film);
        _files.AfterFingerprint = path =>
        {
            _files.AfterFingerprint = null;
            _files.SeedFile(path, 9_999, "somebody's own", FakeImportFileSystem.LongAgo.AddDays(400));
        };

        var result = await RemoveAsync();

        Assert.Equal(ImportReasons.FileOperationFailed, result.Error.Code);
        Assert.Empty(_files.Deleted);

        // Looked at again, it is somebody else's.
        Assert.True((await RemoveAsync()).IsSuccess);
        Assert.Empty(_files.Deleted);
    }

    // -- helpers ----------------------------------------------------------------------------------

    private async Task<Result> RemoveAsync(bool isConflicting = false, bool isAway = false, params string[] adopted)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await ActivatorUtilities.CreateInstance<WorkFileRemoval>(
            scope.ServiceProvider, new FakeAdoptedFiles(adopted), new FakeManagedLibrary(isConflicting, isAway)).RemoveAsync(WorkId);
    }

    /// <summary>A file an import landed for the work, on the disk, on record and in the library.</summary>
    private async Task LandAsync(MediaAssetState state, string fullPath, MediaFileOrigin origin = MediaFileOrigin.Imported)
    {
        var fingerprint = $"fp-{fullPath}";
        _files.SeedFile(fullPath, 1_000, fingerprint);
        var assetId = await RecordLandingAsync(WorkId, fullPath, fingerprint);
        _library.Assets.Add(Asset(state, fullPath, origin, assetId));
    }

    private async Task<Guid> RecordLandingAsync(Guid workId, string fullPath, string fingerprint)
    {
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        var job = NewJob(workId, "/data/staging/gone.mkv");
        job.BeginMatching(DateTimeOffset.UnixEpoch);
        var match = job.RecordMatch(job.SourcePath, 1_000, fingerprint, DateTimeOffset.UnixEpoch);
        match.MarkOperated(fullPath, FakeImportFileSystem.LongAgo);
        database.Jobs.Add(job);
        await database.SaveChangesAsync();
        return match.AssetId;
    }

    private static ImportJob NewJob(Guid workId, string sourcePath) => ImportJob.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), workId, workId, sourcePath, DateTimeOffset.UnixEpoch);

    private static MediaAssetDetail Asset(
        MediaAssetState state, string fullPath, MediaFileOrigin origin = MediaFileOrigin.Imported, Guid? assetId = null, Guid? workId = null)
    {
        var id = new MediaAssetId(assetId ?? Guid.NewGuid());
        var version = new MediaVersionSummary(
            new MediaVersionId(Guid.NewGuid()), Path.GetFileName(fullPath), fullPath, 1, null, [], Origin: origin);
        return new MediaAssetDetail(
            new MediaAssetSummary(id, workId ?? WorkId, state, version.Id, DateTimeOffset.UnixEpoch), [version], []);
    }

    /// <summary>Looks at the same files as the import does. Those in <paramref name="hidden"/> are in a folder nobody may read.</summary>
    private sealed class FakeReader(FakeImportFileSystem files, HashSet<string> hidden) : ILibraryFileReader
    {
        public LibraryFileSight LookAtFile(string fullPath) =>
            hidden.Contains(fullPath) ? new(LibraryFileStatus.Unknown)
            : files.Glance(fullPath) is { } glance ? new(LibraryFileStatus.Present, glance.Size, glance.WrittenAt)
            : new(LibraryFileStatus.Gone);

        public LibraryFolderSight LookAtFolder(string path) => throw new NotSupportedException();

        public IEnumerable<LibraryEntry> Walk(LibraryWalk walk, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string?> FingerprintAsync(string fullPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<byte[]?> ReadSmallFileAsync(string fullPath, int maxBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<string> ListFolders(string path, int limit) => throw new NotSupportedException();
    }

    /// <summary>Answers the reads the removal makes, and refuses every other. Whoever comes first has a file.</summary>
    private sealed class FakeLibrary : ILibraryQuery
    {
        public List<MediaAssetDetail> Assets { get; } = [];

        public Task<IReadOnlyList<MediaAssetSummary>> GetByWorkAsync(Guid workId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaAssetSummary>>(
                Assets.Where(a => a.Asset.WorkId == workId).Select(a => a.Asset).ToList());

        public Task<MediaAssetDetail?> GetAsync(MediaAssetId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Assets.FirstOrDefault(a => a.Asset.Id == id));

        public Task<IReadOnlyList<TrackedMediaFile>> FindFilesAsync(
            IReadOnlyCollection<string> fullPaths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TrackedMediaFile>>(
                Assets.Where(a => fullPaths.Contains(a.Versions[0].FullPath)).DistinctBy(a => a.Versions[0].FullPath).Select(Track).ToList());

        public Task<IReadOnlyList<TrackedMediaFile>> FindFilesOfAssetsAsync(
            IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TrackedMediaFile>>(Assets.Where(a => assetIds.Contains(a.Asset.Id.Value)).Select(Track).ToList());

        private static TrackedMediaFile Track(MediaAssetDetail asset) => new(
            asset.Asset.Id.Value, asset.Asset.WorkId, asset.Asset.State, asset.Versions[0].FullPath, asset.Versions[0].Origin, [], 1);

        public Task<IReadOnlyList<MediaVersionPath>> ListActiveVersionPathsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MediaVersionPath>>([]);

        public Task<IReadOnlyList<MediaAssetSummary>> ListAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitAsync(Guid unitId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<MediaAssetSummary>> GetByUnitsAsync(
            IReadOnlyList<Guid> unitIds,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReleaseQuality?> GetCurrentQualityAsync(Guid unitId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MediaAssetSummary?> FindActiveByPathAsync(string fullPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindActiveWorksUnderAsync(string directory, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
