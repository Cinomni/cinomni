using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;

namespace Cinomni.Import.Tests;

/// <summary>
/// Which folders may be adopted. The folders are pretended, so that the paths of a real server can be
/// judged; the ones that need a disk, links among them, are proved over real folders.
/// </summary>
public sealed class LibraryRootRulesTests
{
    private readonly PretendedDisk _disk = new();
    private readonly List<LibraryRoot> _existing = [];

    [Theory]
    [InlineData(null, "import.library_path_required")]
    [InlineData(" ", "import.library_path_required")]
    [InlineData("/media/\0films", "import.library_path_required")]
    [InlineData("films", "import.library_path_not_absolute")]
    [InlineData("../films", "import.library_path_not_absolute")]
    [InlineData("//server/films", "import.library_path_not_absolute")]
    [InlineData("/", "import.library_path_system")]
    [InlineData("/etc", "import.library_path_system")]
    [InlineData("/media/../etc/ssl", "import.library_path_system")]
    [InlineData("/proc/1/root", "import.library_path_system")]
    [InlineData("/app", "import.library_path_system")]
    [InlineData("/home", "import.library_path_system")]
    [InlineData("/mnt/", "import.library_path_system")]
    [InlineData("/library", "import.library_path_in_library")]
    [InlineData("/library/films", "import.library_path_in_library")]
    [InlineData("/downloads", "import.library_path_reserved")]
    [InlineData("/downloads/old/films", "import.library_path_reserved")]
    [InlineData("/data", "import.library_path_reserved")]
    public void A_folder_that_may_not_be_adopted_is_refused_for_its_own_reason(string? path, string code) =>
        Assert.Equal(code, Check(path).Error.Code);

    [Theory]
    [InlineData("/media/films", "/media/films")]
    [InlineData(" /media/films/ ", "/media/films")]
    [InlineData("/media/films/../series", "/media/series")]
    [InlineData("/media", "/media")]
    [InlineData("/mnt/disk", "/mnt/disk")]
    [InlineData("/home/somebody/films", "/home/somebody/films")]
    // Beginning with the same letters is not being inside.
    [InlineData("/library2", "/library2")]
    [InlineData("/application", "/application")]
    public void Any_other_is_kept_as_its_canonical_path(string path, string canonical) =>
        Assert.Equal(canonical, Check(path).Value);

    [Theory]
    [InlineData(LibraryFolderStatus.NotFound, "import.library_path_not_found")]
    [InlineData(LibraryFolderStatus.NotADirectory, "import.library_path_not_a_folder")]
    [InlineData(LibraryFolderStatus.Unreadable, "import.library_path_not_readable")]
    public void What_the_disk_says_is_told_apart(LibraryFolderStatus status, string code)
    {
        _disk.Status = status;

        Assert.Equal(code, Check("/media/films").Error.Code);
    }

    [Fact]
    public void No_two_folders_may_hold_the_same_file()
    {
        _existing.Add(LibraryRoot.Create(LibraryRootKind.Adopted, "Old films", "/media/films", autoAdopt: false, DateTimeOffset.UnixEpoch));

        Assert.All(
            ["/media/films", "/media/films/new", "/media"],
            path => Assert.Equal("import.library_path_already_added", Check(path).Error.Code));
        Assert.Contains("Old films", Check("/media/films").Error.Message, StringComparison.Ordinal);
        Assert.True(Check("/media/films 2").IsSuccess);
    }

    [Fact]
    public void The_library_mounted_a_second_time_is_known_by_its_mark()
    {
        // One folder of the server under two names in the container, which nothing in the paths connects.
        var mark = Guid.NewGuid();
        var library = LibraryRoot.Create(LibraryRootKind.Managed, "Library", "/library", autoAdopt: false, DateTimeOffset.UnixEpoch);
        library.Recognise(mark, DateTimeOffset.UnixEpoch);
        _existing.Add(library);
        _disk.Marks["/media/disk/films"] = mark;
        _disk.Marks["/media/another"] = Guid.NewGuid();

        Assert.All(
            ["/media/disk/films", "/media/disk/films/Kids", "/media/disk", "/media"],
            path => Assert.Equal("import.library_path_in_library", Check(path).Error.Code));
        Assert.True(Check("/media/another").IsSuccess);
        Assert.True(Check("/media/disk/shows").IsSuccess);
    }

    private Kernel.Results.Result<string> Check(string? path) =>
        new LibraryRootRules(new ImportOptions { LibraryRoot = "/library", StagingRoot = "/downloads" }, new LibraryFolderOptions(), new Reserved(), _disk)
            .Check(path, _existing);

    private sealed class Reserved : IReservedFolders
    {
        public IReadOnlyList<ReservedFolder> List() => [new("downloads", "/downloads"), new("backups", "/data/backups")];
    }

    private sealed class PretendedDisk : ILibraryFileReader
    {
        public LibraryFolderStatus Status { get; set; } = LibraryFolderStatus.Available;

        public Dictionary<string, Guid> Marks { get; } = [];

        public LibraryFolderSight LookAtFolder(string path) =>
            new(Status, Mark: Marks.TryGetValue(path.Replace('\\', '/'), out var mark) ? mark : null);

        public IEnumerable<LibraryEntry> Walk(LibraryWalk walk, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public LibraryFileSight LookAtFile(string fullPath) => throw new NotSupportedException();

        public Task<string?> FingerprintAsync(string fullPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<byte[]?> ReadSmallFileAsync(string fullPath, int maxBytes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<string> ListFolders(string path, int limit)
        {
            var top = path.Replace('\\', '/') + "/";
            return [.. Marks.Keys.Where(folder => folder.StartsWith(top, StringComparison.Ordinal)).Select(folder => folder[top.Length..].Split('/')[0]).Distinct()];
        }
    }
}
