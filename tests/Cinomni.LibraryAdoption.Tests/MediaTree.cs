using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

// Permissions, links and names that are not text are what a library folder really brings, and they are the
// ones of the system Cinomni runs on.
[assembly: SupportedOSPlatform("linux")]

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>A folder of made-up videos on the real disk, and what it takes to prove nobody touched it.</summary>
internal sealed class MediaTree
{
    /// <summary>Old enough that no scan thinks the file is still being written.</summary>
    private static readonly DateTime LongAgo = new(2020, 5, 17, 12, 0, 0, DateTimeKind.Utc);

    public MediaTree(string root)
    {
        Root = root;
        Directory.CreateDirectory(root);
    }

    public string Root { get; }

    public string PathOf(string relative) => Path.Combine(Root, relative);

    /// <summary>
    /// Writes a video. Two of them have the same content only when <paramref name="content"/> says so;
    /// otherwise the path makes each one different.
    /// </summary>
    public string Video(string relative, int seconds = 6000, int height = 1080, string? content = null)
    {
        var body = new StringBuilder($"video seconds={seconds} height={height}\n");
        while (body.Length < 400)
        {
            body.Append(content ?? relative).Append('\n');
        }

        return Write(relative, body.ToString());
    }

    public string Write(string relative, string text)
    {
        var path = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, LongAgo);
        return path;
    }

    public void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(to))!);
        File.Move(PathOf(from), PathOf(to));
    }

    public void Delete(string relative) => File.Delete(PathOf(relative));

    /// <summary>
    /// Takes the permission to write away from every folder and file, or gives it back. A folder adopted
    /// from a read-only mount is like this, and whatever tries to write into it fails out loud.
    /// </summary>
    public void SetWritable(bool writable)
    {
        const UnixFileMode Write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        var folders = Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories).Append(Root);
        foreach (var path in folders.Concat(Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)))
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, writable ? mode | UnixFileMode.UserWrite : mode & ~Write);
        }
    }

    /// <summary>
    /// Everything there is below the folder: each name, and for a file its size, its time and the digest of
    /// its content. Two equal inventories mean that nothing was written, renamed, added or removed.
    /// </summary>
    public IReadOnlyList<string> Inventory() =>
    [
        .. new DirectoryInfo(Root)
            .EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(entry => entry switch
            {
                { LinkTarget: { } target } => $"{entry.FullName} -> {target}",
                FileInfo file => $"{file.FullName} {file.Length} {file.LastWriteTimeUtc.Ticks} {file.UnixFileMode} {DigestOf(file.FullName)}",
                _ => $"{entry.FullName}/ {entry.LastWriteTimeUtc.Ticks}",
            })
            .Order(StringComparer.Ordinal),
    ];

    private static string DigestOf(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
