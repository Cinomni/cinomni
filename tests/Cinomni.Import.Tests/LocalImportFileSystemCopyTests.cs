using Cinomni.Import.Contracts;
using Cinomni.Import.Files;

namespace Cinomni.Import.Tests;

/// <summary>
/// The copy the real adapter falls back to when the library is on another filesystem. A library must never
/// show half a film under its real name, whatever interrupted the copy, and a full disk is asked about
/// before it is filled.
/// </summary>
public sealed class LocalImportFileSystemCopyTests : IDisposable
{
    private readonly string _staging = Directory.CreateTempSubdirectory("cinomni-import-copy-").FullName;
    private readonly string _library = Path.Combine(TestMachine.AnotherFilesystem ?? Path.GetTempPath(), $"cinomni-library-{Guid.NewGuid():N}");
    private readonly LocalImportFileSystem _fileSystem = new();

    public LocalImportFileSystemCopyTests() => Directory.CreateDirectory(_library);

    public void Dispose()
    {
        Directory.Delete(_staging, recursive: true);
        Directory.Delete(_library, recursive: true);
    }

    [CrossFilesystemFact]
    public async Task A_copy_is_reported_as_one_and_leaves_nothing_else_behind()
    {
        var (source, target) = Arrange("the whole film");
        var asked = new List<long>();

        var performed = await _fileSystem.HardlinkOrCopyAsync(source, target, bytes =>
        {
            asked.Add(bytes);
            return true;
        });

        Assert.Equal(FileOperationType.Copy, performed);
        Assert.Equal("the whole film", await File.ReadAllTextAsync(target));
        Assert.Equal([new FileInfo(source).Length], asked);
        Assert.Equal([target], Directory.GetFiles(_library));
    }

    [CrossFilesystemFact]
    public async Task What_an_interrupted_copy_left_is_replaced_and_never_taken_for_the_film()
    {
        // A process killed half-way leaves its unfinished copy, under a name no scan takes for a video.
        var (source, target) = Arrange("the whole film");
        var unfinished = LocalImportFileSystem.UnfinishedCopyOf(target);
        await File.WriteAllTextAsync(unfinished, "the wh");
        Assert.False(File.Exists(target));

        await _fileSystem.HardlinkOrCopyAsync(source, target);

        Assert.Equal("the whole film", await File.ReadAllTextAsync(target));
        Assert.False(File.Exists(unfinished));
    }

    [CrossFilesystemFact]
    public async Task A_copy_that_does_not_fit_is_not_started()
    {
        var (source, target) = Arrange("the whole film");

        await Assert.ThrowsAsync<LibraryFullException>(() => _fileSystem.HardlinkOrCopyAsync(source, target, _ => false));

        Assert.Empty(Directory.GetFiles(_library));
        Assert.True(File.Exists(source));
    }

    [CrossFilesystemFact]
    public async Task An_unfinished_copy_that_became_a_link_is_removed_and_never_written_through()
    {
        var (source, target) = Arrange("the whole film");
        var somebodys = Path.Combine(_library, "somebody's.txt");
        await File.WriteAllTextAsync(somebodys, "theirs");
        File.CreateSymbolicLink(LocalImportFileSystem.UnfinishedCopyOf(target), somebodys);

        await _fileSystem.HardlinkOrCopyAsync(source, target);

        Assert.Equal("theirs", await File.ReadAllTextAsync(somebodys));
        Assert.Equal("the whole film", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public void Only_an_empty_folder_that_is_there_looks_emptied()
    {
        Assert.True(_fileSystem.RootIsEmpty(_library));
        File.WriteAllText(Path.Combine(_library, "anything"), string.Empty);
        Assert.False(_fileSystem.RootIsEmpty(_library));
        Assert.False(_fileSystem.RootIsEmpty(Path.Combine(_library, "not there")));
    }

    [Fact]
    public void A_full_disk_is_told_from_any_other_failure()
    {
        var full = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;

        Assert.True(LibraryFullException.IsDiskFull(new LibraryFullException()));
        Assert.True(LibraryFullException.IsDiskFull(new IOException("No space left on device", full)));
        Assert.False(LibraryFullException.IsDiskFull(new IOException("Permission denied", 13)));
    }

    private (string Source, string Target) Arrange(string content)
    {
        var source = Path.Combine(_staging, "film.mkv");
        File.WriteAllText(source, content);
        return (source, Path.Combine(_library, "Film (2024).mkv"));
    }
}
