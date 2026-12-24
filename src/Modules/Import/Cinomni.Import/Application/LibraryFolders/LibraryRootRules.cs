using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Backup;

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

        if (Overlaps(importOptions.LibraryRoot, canonical, real))
        {
            return Refuse(LibraryFolderErrors.OverlapsLibrary);
        }

        foreach (var folder in reserved.List())
        {
            if (Overlaps(folder.Path, canonical, real))
            {
                return Refuse(LibraryFolderErrors.OverlapsReserved(folder.Purpose));
            }
        }

        foreach (var root in existing)
        {
            if (Overlaps(root.Path, canonical, real))
            {
                return Refuse(LibraryFolderErrors.OverlapsRoot(root.Name));
            }
        }

        return Result<string>.Success(canonical);
    }

    private static bool IsSystem(string path) =>
        path == Path.GetPathRoot(path)
        || TooBroad.Contains(path, StringComparer.Ordinal)
        || SystemTrees.Any(tree => path == tree || path.StartsWith(tree + "/", StringComparison.Ordinal));

    private static bool Overlaps(string? other, string canonical, string real)
    {
        if (string.IsNullOrWhiteSpace(other))
        {
            return false;
        }

        // Contains resolves the folder itself when it is a link; the real path also covers a link higher up.
        var realOther = PathGuard.RealPath(Path.GetFullPath(other)) ?? other;
        return BackupRoot.Contains(other, canonical) || BackupRoot.Contains(canonical, other)
            || BackupRoot.Contains(realOther, real) || BackupRoot.Contains(real, realOther);
    }

    private static Result<string> Refuse(Error error) => Result<string>.Failure(error);
}
