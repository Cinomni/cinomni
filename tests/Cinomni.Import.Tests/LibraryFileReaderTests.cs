using System.Runtime.Versioning;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;

namespace Cinomni.Import.Tests;

/// <summary>
/// The walk over a library folder, on a real disk. Its order is what lets an interrupted scan carry on, and
/// what it never enters is what keeps a scan inside the folder it was given.
/// </summary>
public sealed class LibraryFileReaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cinomni-library-walk-").FullName;
    private readonly LocalLibraryFileReader _reader = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_walk_carries_on_from_any_path_it_gave()
    {
        // Names chosen so that the order of whole paths is not the order of a walk folder by folder.
        string[] paths = ["b/2.mkv", "b/1.mkv", "b.mkv", "a b/x.mkv", "a/c/d.mkv", "a/z.mkv", "B/0.mkv", "a.b/y.mkv", "ñ/1.mkv", "z.mkv"];
        foreach (var path in paths)
        {
            Write(path);
        }

        var whole = Files(Walk());
        Assert.Equal(paths.Order(StringComparer.Ordinal), whole.Order(StringComparer.Ordinal));

        for (var at = 0; at < whole.Count; at++)
        {
            Assert.Equal(whole.Skip(at + 1), Files(Walk(after: whole[at])));
        }

        // The file it stopped at may be gone by the time it carries on.
        Assert.Equal(whole.Where(path => path is not "a/c/d.mkv").Skip(whole.IndexOf("a/c/d.mkv")), Files(DeleteThenWalk("a/c/d.mkv")));
    }

    [SymbolicLinkFact]
    public void A_link_is_never_followed()
    {
        var outside = Directory.CreateTempSubdirectory("cinomni-library-outside-");
        try
        {
            File.WriteAllText(Path.Combine(outside.FullName, "private.mkv"), "x");
            Write("film.mkv");
            Directory.CreateSymbolicLink(Path.Combine(_root, "elsewhere"), outside.FullName);
            Directory.CreateSymbolicLink(Path.Combine(_root, "itself"), _root);
            File.CreateSymbolicLink(Path.Combine(_root, "another.mkv"), Path.Combine(_root, "film.mkv"));

            var entries = Walk().ToList();

            Assert.Equal(["film.mkv"], Files(entries));
            Assert.Equal(3, entries.Count(entry => entry.Kind == LibraryEntryKind.Link));
        }
        finally
        {
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void Depth_length_and_size_of_a_folder_have_limits()
    {
        Write("1/2/3/deep.mkv");
        Write("1/2/fine.mkv");
        var shallow = Walk(maxDepth: 3).ToList();
        Assert.Equal(["1/2/fine.mkv"], Files(shallow));
        Assert.Equal(["TooDeep 1/2/3"], Skipped(shallow));

        Write($"{new string('x', 200)}.mkv");
        Assert.Contains(Walk(maxPathBytes: _root.Length + 100), entry => entry.Kind == LibraryEntryKind.PathTooLong);

        for (var file = 0; file < 5; file++)
        {
            Write($"many/{file}.mkv");
        }

        Assert.Equal(LibraryEntryKind.TooMany, Walk(maxEntries: 4).Last().Kind);
    }

    [Fact]
    public void Folders_of_the_application_and_folders_to_skip_are_not_entered()
    {
        Write("films/film.mkv");
        Write("staging/partial.mkv");
        Write("skip me/other.mkv");

        var entries = Walk(excluded: [Path.Combine(_root, "staging")]).ToList();

        Assert.Equal(["films/film.mkv"], Files(entries));
        Assert.Equal(["ExtraFolder skip me", "ReservedFolder staging"], Skipped(entries));
    }

    [Fact]
    public void A_folder_is_looked_at_before_it_is_believed_empty()
    {
        Assert.Equal((LibraryFolderStatus.Available, true), Look(_root));

        // What a freshly made volume holds is not content.
        Directory.CreateDirectory(Path.Combine(_root, "lost+found"));
        Assert.Equal((LibraryFolderStatus.Available, true), Look(_root));

        Write("film.mkv");
        Assert.Equal((LibraryFolderStatus.Available, false), Look(_root));
        Assert.Equal(LibraryFolderStatus.NotADirectory, Look(Path.Combine(_root, "film.mkv")).Status);
        Assert.Equal(LibraryFolderStatus.NotFound, Look(Path.Combine(_root, "nowhere")).Status);

        (LibraryFolderStatus Status, bool IsEmpty) Look(string path)
        {
            var sight = _reader.LookAtFolder(path);
            return (sight.Status, sight.IsEmpty);
        }
    }

    [UnixHardlinkFact]
    [UnsupportedOSPlatform("windows")]
    public void What_cannot_be_looked_at_is_not_gone()
    {
        Write("closed/film.mkv");
        var closed = Path.Combine(_root, "closed");
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            Assert.Equal(LibraryFileStatus.Unknown, _reader.LookAtFile(Path.Combine(closed, "film.mkv")).Status);
            Assert.Equal(LibraryEntryKind.Unreadable, Assert.Single(Walk()).Kind);
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(LibraryFileStatus.Present, _reader.LookAtFile(Path.Combine(closed, "film.mkv")).Status);
        Assert.Equal(LibraryFileStatus.Gone, _reader.LookAtFile(Path.Combine(closed, "other.mkv")).Status);
    }

    [Fact]
    public async Task A_small_file_is_read_only_while_it_is_small()
    {
        Write("movie.nfo");

        Assert.NotNull(await _reader.ReadSmallFileAsync(Path.Combine(_root, "movie.nfo"), maxBytes: 100));
        Assert.Null(await _reader.ReadSmallFileAsync(Path.Combine(_root, "movie.nfo"), maxBytes: 3));
        Assert.Null(await _reader.ReadSmallFileAsync(Path.Combine(_root, "other.nfo"), maxBytes: 100));
    }

    private void Write(string path)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "content");
    }

    private IEnumerable<LibraryEntry> DeleteThenWalk(string path)
    {
        File.Delete(Path.Combine(_root, path));
        return Walk(after: path);
    }

    private IEnumerable<LibraryEntry> Walk(
        string? after = null, int maxDepth = 32, int maxPathBytes = 2000, int maxEntries = 1000, string[]? excluded = null) =>
        _reader.Walk(new LibraryWalk(
            _root,
            after,
            SkipFolder: name => name == "skip me" ? LibrarySkipReason.ExtraFolder : null,
            SkipFile: name => name.EndsWith(".mkv", StringComparison.Ordinal) ? null : LibrarySkipReason.NotVideo,
            excluded ?? [],
            maxDepth,
            maxPathBytes,
            maxEntries));

    private static IEnumerable<string> Skipped(IEnumerable<LibraryEntry> entries) =>
        entries.Where(entry => entry.Kind == LibraryEntryKind.Skipped).Select(entry => $"{entry.Skip} {entry.RelativePath}");

    private static List<string> Files(IEnumerable<LibraryEntry> entries) =>
        [.. entries.Where(entry => entry.Kind == LibraryEntryKind.File).Select(entry => entry.RelativePath)];
}
