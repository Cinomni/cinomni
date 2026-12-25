using Cinomni.Import.Contracts;

namespace Cinomni.Import.Files;

/// <summary>Whether a library folder can be read at all right now.</summary>
public enum LibraryFolderStatus
{
    Available = 1,
    NotFound = 2,
    NotADirectory = 3,
    Unreadable = 4,
}

/// <param name="IsEmpty">Nothing in it, or only what the filesystem itself puts there.</param>
/// <param name="Device">The filesystem it is on, in the form a file's identity starts with.</param>
/// <param name="Identity">Device and inode of the folder itself, or null where the filesystem numbers none.</param>
/// <param name="Mark">The mark of a library Cinomni imports into, when the folder carries one.</param>
public sealed record LibraryFolderSight(
    LibraryFolderStatus Status, bool IsEmpty = false, string? Device = null, string? Identity = null, Guid? Mark = null);

/// <summary>Whether a file the library knows is still where it was.</summary>
public enum LibraryFileStatus
{
    Present = 1,
    Gone = 2,

    /// <summary>It could not be looked at. Not the same as gone, and never treated as if it were.</summary>
    Unknown = 3,
}

/// <param name="Identity">Device and inode, or null where the filesystem numbers no files.</param>
public sealed record LibraryFileSight(
    LibraryFileStatus Status,
    long Size = 0,
    DateTimeOffset ModifiedAt = default,
    string? Identity = null);

/// <summary>What a walk found at one path.</summary>
public enum LibraryEntryKind
{
    /// <summary>A media file.</summary>
    File = 1,

    /// <summary>Something that is not media to keep; a whole folder counts once.</summary>
    Skipped = 2,

    /// <summary>A symbolic link, which is never followed.</summary>
    Link = 3,

    /// <summary>A file or folder that is there and could not be read.</summary>
    Unreadable = 4,

    /// <summary>A name that is not valid text, so no program that uses text can open it.</summary>
    UnreadableName = 5,

    PathTooLong = 6,

    /// <summary>A folder with more entries than one folder may have. The walk ends here.</summary>
    TooMany = 7,
}

/// <param name="ChangedAt">When the file last changed in any way, landing under this name included.</param>
/// <param name="Skip">Why it was left out; only on a <see cref="LibraryEntryKind.Skipped"/> entry.</param>
public sealed record LibraryEntry(
    LibraryEntryKind Kind,
    string RelativePath,
    long Size = 0,
    DateTimeOffset ModifiedAt = default,
    string? Identity = null,
    DateTimeOffset ChangedAt = default,
    LibrarySkipReason? Skip = null);

/// <summary>How to walk a library folder.</summary>
/// <param name="After">Resume after this path, in the order the walk itself uses.</param>
/// <param name="SkipFolder">Why a folder of this name is left out, or null to read it.</param>
/// <param name="SkipFile">Why a file of this name is left out, or null to look at it.</param>
/// <param name="Excluded">Folders of Cinomni's own that must not be read even if they lie inside.</param>
public sealed record LibraryWalk(
    string Root,
    string? After,
    Func<string, LibrarySkipReason?> SkipFolder,
    Func<string, LibrarySkipReason?> SkipFile,
    IReadOnlyCollection<string> Excluded,
    int MaxDepth,
    int MaxPathBytes,
    int MaxEntriesPerFolder);

/// <summary>
/// Everything the library folders may do to a disk: look. There is no method here that writes, moves or
/// deletes, and the code that scans and adopts is given nothing else, so a folder somebody already had
/// cannot be changed by a mistake in it.
/// </summary>
public interface ILibraryFileReader
{
    LibraryFolderSight LookAtFolder(string path);

    /// <summary>
    /// The entries below a folder in a fixed order, so that a walk that was interrupted carries on from
    /// the last path it saved. Lazy: nothing is held for the whole tree.
    /// </summary>
    IEnumerable<LibraryEntry> Walk(LibraryWalk walk, CancellationToken cancellationToken = default);

    LibraryFileSight LookAtFile(string fullPath);

    /// <summary>The content fingerprint of a file, or null when it could not be read.</summary>
    Task<string?> FingerprintAsync(string fullPath, CancellationToken cancellationToken = default);

    /// <summary>A small file's bytes; null when there is none, it is too large or it cannot be read.</summary>
    Task<byte[]?> ReadSmallFileAsync(string fullPath, int maxBytes, CancellationToken cancellationToken = default);

    /// <summary>The names of the folders directly inside a folder; empty when it cannot be read.</summary>
    IReadOnlyList<string> ListFolders(string path, int limit);
}
