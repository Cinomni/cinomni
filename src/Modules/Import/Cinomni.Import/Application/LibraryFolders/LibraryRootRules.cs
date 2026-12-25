using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Decides whether a folder may be adopted. Every refusal has a code of its own and says what to do,
/// because the person reading it is standing in front of a path they believe is right.
/// </summary>
public sealed class LibraryRootRules(
    ImportOptions importOptions,
    LibraryFolderOptions options,
    IReservedFolders reserved,
    ILibraryFileReader reader)
{
    /// <summary>
    /// Trees that belong to the operating system or to the application. A mount is never inside one of
    /// these except <c>/mnt</c>, <c>/media</c>, <c>/srv</c>, <c>/data</c> or a home, which are all allowed.
    /// </summary>
    private static readonly string[] SystemTrees =
    [
        "/app", "/bin", "/boot", "/dev", "/etc", "/lib", "/lib32", "/lib64", "/libx32", "/proc", "/root", "/run", "/sbin",
        "/sys", "/usr", "/var",
    ];

    /// <summary>Top-level folders that only hold other people's folders: adopting one takes in everything.</summary>
    private static readonly string[] TooBroad = ["/home", "/mnt", "/opt", "/srv", "/tmp"];

    /// <summary>How many of the folders in it are looked into for the library's mark.</summary>
    private const int MaxFoldersLookedInto = 200;

    /// <summary>The canonical path to store, or why the folder cannot be adopted.</summary>
    /// <param name="existing">The folders already known, the managed library included.</param>
    public Result<string> Check(string? path, IReadOnlyCollection<LibraryRoot> existing)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            return Refuse(LibraryFolderErrors.PathRequired);
        }

        var typed = path.Trim();
        if (!Path.IsPathFullyQualified(typed) || typed.StartsWith("//", StringComparison.Ordinal)
            || typed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return Refuse(LibraryFolderErrors.PathNotAbsolute);
        }

        string canonical;
        try
        {
            canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(typed));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Refuse(LibraryFolderErrors.PathNotAbsolute);
        }

        if (canonical.Length > LibraryRoot.PathMaxLength)
        {
            return Refuse(LibraryFolderErrors.PathTooLong);
        }

        // Judged twice, as it is written and where it leads: a link into /etc is /etc.
        var real = PathGuard.RealPath(canonical) is { } resolved ? Path.TrimEndingDirectorySeparator(resolved) : canonical;
        if (IsSystem(canonical) || IsSystem(real))
        {
            return Refuse(LibraryFolderErrors.SystemFolder);
        }

        switch (reader.LookAtFolder(canonical).Status)
        {
            case LibraryFolderStatus.NotFound:
                return Refuse(LibraryFolderErrors.FolderNotFound(options.AdoptionBase));
            case LibraryFolderStatus.NotADirectory:
                return Refuse(LibraryFolderErrors.NotAFolder);
            case LibraryFolderStatus.Unreadable:
                return Refuse(LibraryFolderErrors.FolderNotReadable);
        }

        if (FolderOverlap.Between(importOptions.LibraryRoot, canonical))
        {
            return Refuse(LibraryFolderErrors.OverlapsLibrary);
        }

        foreach (var folder in reserved.List())
        {
            if (FolderOverlap.Between(folder.Path, canonical))
            {
                return Refuse(LibraryFolderErrors.OverlapsReserved(folder.Purpose));
            }
        }

        foreach (var root in existing)
        {
            if (FolderOverlap.Between(root.Path, canonical))
            {
                return Refuse(LibraryFolderErrors.OverlapsRoot(root.Name));
            }
        }

        return existing.FirstOrDefault(root => root.Kind == LibraryRootKind.Managed)?.MarkId is { } mark && IsAroundTheLibrary(canonical, mark)
            ? Refuse(LibraryFolderErrors.CarriesLibraryMark)
            : Result<string>.Success(canonical);
    }

    /// <summary>
    /// Whether the folder is the library under another name, lies in it or holds it. The same folder of the
    /// server mounted twice has two paths that nothing else connects, so the library's mark is looked for: in
    /// the folder, in those that hold it, and in the first ones on the two levels below it.
    /// </summary>
    private bool IsAroundTheLibrary(string folder, Guid mark)
    {
        for (var around = folder; around is not null; around = Path.GetDirectoryName(around))
        {
            if (reader.LookAtFolder(around).Mark == mark)
            {
                return true;
            }
        }

        var children = Below(folder);
        return children.Concat(children.SelectMany(Below)).Take(MaxFoldersLookedInto).Any(inside => reader.LookAtFolder(inside).Mark == mark);
    }

    private IReadOnlyList<string> Below(string folder) =>
        [.. reader.ListFolders(folder, MaxFoldersLookedInto).Select(name => Path.Combine(folder, name))];

    private static bool IsSystem(string path) =>
        path == Path.GetPathRoot(path)
        || TooBroad.Contains(path, StringComparer.Ordinal)
        || SystemTrees.Any(tree => path == tree || path.StartsWith(tree + "/", StringComparison.Ordinal));

    private static Result<string> Refuse(Error error) => Result<string>.Failure(error);
}
