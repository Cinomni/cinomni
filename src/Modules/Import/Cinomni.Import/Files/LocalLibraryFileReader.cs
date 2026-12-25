using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using Cinomni.Import.Contracts;

namespace Cinomni.Import.Files;

/// <summary>Production <see cref="ILibraryFileReader"/> over the local filesystem.</summary>
public sealed class LocalLibraryFileReader : ILibraryFileReader
{
    /// <summary>What a name holds where the disk had bytes that are not text.</summary>
    private const char NotText = '\uFFFD';

    /// <summary>Folders the filesystem or the appliance puts at the top of an otherwise empty volume.</summary>
    private static readonly HashSet<string> FurnitureOfAnEmptyVolume = new(StringComparer.OrdinalIgnoreCase)
    {
        "lost+found", "@eaDir", "#recycle", "$RECYCLE.BIN", "System Volume Information", ".Trash-1000", ".DS_Store", LibraryMark.FileName,
    };

    public LibraryFolderSight LookAtFolder(string path)
    {
        switch (FileStats.TryRead(path, followLinks: true, out var stat))
        {
            case FileStatOutcome.Gone:
                return new LibraryFolderSight(LibraryFolderStatus.NotFound);
            case FileStatOutcome.Unknown:
                return new LibraryFolderSight(LibraryFolderStatus.Unreadable);
        }

        if (stat.Kind != FileStatKind.Directory)
        {
            return new LibraryFolderSight(LibraryFolderStatus.NotADirectory);
        }

        try
        {
            var isEmpty = Names(path).All(FurnitureOfAnEmptyVolume.Contains);
            return new LibraryFolderSight(LibraryFolderStatus.Available, isEmpty, DeviceOf(stat), IdentityOf(stat), LibraryMark.Read(path));
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return new LibraryFolderSight(LibraryFolderStatus.Unreadable);
        }
    }

    public IEnumerable<LibraryEntry> Walk(LibraryWalk walk, CancellationToken cancellationToken = default)
    {
        var excluded = walk.Excluded.Select(Path.TrimEndingDirectorySeparator).ToHashSet(StringComparer.Ordinal);
        var open = new Stack<OpenFolder>();
        var resume = walk.After?.Split('/');

        if (Open(walk, string.Empty, resume, depth: 0) is not { } top)
        {
            yield return new LibraryEntry(LibraryEntryKind.Unreadable, string.Empty);
            yield break;
        }

        open.Push(top);
        while (open.TryPeek(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (folder.Next >= folder.Names.Count)
            {
                open.Pop();
                if (folder.IsTruncated)
                {
                    yield return new LibraryEntry(LibraryEntryKind.TooMany, folder.RelativePath);
                    yield break;
                }

                continue;
            }

            var name = folder.Names[folder.Next++];
            var relativePath = folder.RelativePath.Length == 0 ? name : $"{folder.RelativePath}/{name}";
            var fullPath = Path.Combine(walk.Root, relativePath);
            var isResumePoint = folder.Resume is { Length: > 0 } && name == folder.Resume[0];
            if (isResumePoint && folder.Resume!.Length == 1)
            {
                // The last path the interrupted walk saved: everything up to and including it is done.
                continue;
            }

            var outcome = FileStats.TryRead(fullPath, followLinks: false, out var stat);
            if (outcome == FileStatOutcome.Found && stat.Kind == FileStatKind.Directory)
            {
                var skip = walk.SkipFolder(name)
                    ?? (excluded.Contains(fullPath) ? LibrarySkipReason.ReservedFolder
                        : folder.Depth + 1 >= walk.MaxDepth ? LibrarySkipReason.TooDeep
                        : null);
                if (skip is not null)
                {
                    yield return new LibraryEntry(LibraryEntryKind.Skipped, relativePath, Skip: skip);
                }
                else if (Encoding.UTF8.GetByteCount(fullPath) > walk.MaxPathBytes)
                {
                    yield return new LibraryEntry(LibraryEntryKind.PathTooLong, relativePath);
                }
                else if (Open(walk, relativePath, isResumePoint ? folder.Resume![1..] : null, folder.Depth + 1) is { } child)
                {
                    open.Push(child);
                }
                else
                {
                    yield return new LibraryEntry(LibraryEntryKind.Unreadable, relativePath);
                }

                continue;
            }

            if (Describe(walk, name, relativePath, fullPath, outcome, stat) is { } entry)
            {
                yield return entry;
            }
        }
    }

    private static LibraryEntry? Describe(
        LibraryWalk walk,
        string name,
        string relativePath,
        string fullPath,
        FileStatOutcome outcome,
        FileStat stat)
    {
        if (outcome == FileStatOutcome.Found && stat.Kind == FileStatKind.Link)
        {
            return new LibraryEntry(LibraryEntryKind.Link, relativePath);
        }

        var skip = walk.SkipFile(name)
            ?? (outcome == FileStatOutcome.Found && stat.Kind == FileStatKind.Other ? LibrarySkipReason.SpecialFile : null);
        if (skip is not null)
        {
            return new LibraryEntry(LibraryEntryKind.Skipped, relativePath, Skip: skip);
        }

        if (outcome != FileStatOutcome.Found)
        {
            // Listed a moment ago and not there now: either it was just removed, or its name could not be
            // turned into text and back.
            return outcome == FileStatOutcome.Unknown ? new LibraryEntry(LibraryEntryKind.Unreadable, relativePath)
                : name.Contains(NotText) ? new LibraryEntry(LibraryEntryKind.UnreadableName, relativePath)
                : null;
        }

        return Encoding.UTF8.GetByteCount(fullPath) > walk.MaxPathBytes
            ? new LibraryEntry(LibraryEntryKind.PathTooLong, relativePath)
            : new LibraryEntry(LibraryEntryKind.File, relativePath, stat.Size, stat.ModifiedAt, IdentityOf(stat), stat.ChangedAt);
    }

    public LibraryFileSight LookAtFile(string fullPath)
    {
        switch (FileStats.TryRead(fullPath, followLinks: false, out var stat))
        {
            case FileStatOutcome.Unknown:
                return new LibraryFileSight(LibraryFileStatus.Unknown);
            case FileStatOutcome.Gone:
                return new LibraryFileSight(IsListedUnderAnUnreadableName(fullPath)
                    ? LibraryFileStatus.Unknown
                    : LibraryFileStatus.Gone);
        }

        return stat.Kind switch
        {
            FileStatKind.File => new LibraryFileSight(LibraryFileStatus.Present, stat.Size, stat.ModifiedAt, IdentityOf(stat)),
            // A folder recorded because it could not be read stops being a problem once it can be.
            FileStatKind.Directory when LookAtFolder(fullPath).Status != LibraryFolderStatus.Available =>
                new LibraryFileSight(LibraryFileStatus.Unknown),
            _ => new LibraryFileSight(LibraryFileStatus.Gone),
        };
    }

    public async Task<string?> FingerprintAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        try
        {
            // Sharing everything asks for no lock, which a read-only mount may refuse.
            return await ContentFingerprint.ComputeAsync(fullPath, FileShare.ReadWrite | FileShare.Delete, cancellationToken);
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return null;
        }
    }

    public async Task<byte[]?> ReadSmallFileAsync(string fullPath, int maxBytes, CancellationToken cancellationToken = default)
    {
        try
        {
            if (FileStats.TryRead(fullPath, followLinks: false, out var stat) != FileStatOutcome.Found
                || stat.Kind != FileStatKind.File
                || stat.Size > maxBytes)
            {
                return null;
            }

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[maxBytes];
            var read = await stream.ReadAtLeastAsync(buffer, maxBytes, throwOnEndOfStream: false, cancellationToken);
            return buffer[..read];
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return null;
        }
    }

    public IReadOnlyList<string> ListFolders(string path, int limit)
    {
        try
        {
            return
            [
                .. Names(path)
                    .Where(name => !name.StartsWith('.') && !name.Contains(NotText) && !FurnitureOfAnEmptyVolume.Contains(name))
                    .Where(name => FileStats.TryRead(Path.Combine(path, name), followLinks: false, out var stat) == FileStatOutcome.Found
                        && stat.Kind == FileStatKind.Directory)
                    .Take(limit)
                    .Order(StringComparer.OrdinalIgnoreCase),
            ];
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return [];
        }
    }

    /// <summary>One folder of the walk: its names in order, and how far through them it is.</summary>
    private sealed class OpenFolder
    {
        public required string RelativePath { get; init; }

        public required List<string> Names { get; init; }

        public required bool IsTruncated { get; init; }

        public required int Depth { get; init; }

        /// <summary>What is left of the path to resume after, below this folder; null once it is behind.</summary>
        public required string[]? Resume { get; init; }

        public int Next { get; set; }
    }

    private static OpenFolder? Open(LibraryWalk walk, string relativePath, string[]? resume, int depth)
    {
        try
        {
            var names = new List<string>();
            var truncated = false;
            foreach (var name in Names(Path.Combine(walk.Root, relativePath)))
            {
                if (name == LibraryMark.FileName)
                {
                    // Cinomni's own: nobody needs to be told that it was left out.
                    continue;
                }

                if (names.Count >= walk.MaxEntriesPerFolder)
                {
                    truncated = true;
                    break;
                }

                // Whole folders the interrupted walk finished are left out here, so nothing in them is
                // looked at again.
                if (resume is not { Length: > 0 } || string.CompareOrdinal(name, resume[0]) >= 0)
                {
                    names.Add(name);
                }
            }

            // The order is this list's own: what the disk returns depends on the filesystem, and a walk
            // that resumes has to agree with the one that stopped.
            names.Sort(StringComparer.Ordinal);
            return new OpenFolder
            {
                RelativePath = relativePath,
                Names = names,
                IsTruncated = truncated,
                Depth = depth,
                Resume = resume,
            };
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a path that "is not there" is one whose real name is not text: listing the folder still
    /// shows it under the same replaced name.
    /// </summary>
    private static bool IsListedUnderAnUnreadableName(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (!name.Contains(NotText) || Path.GetDirectoryName(fullPath) is not { } folder)
        {
            return false;
        }

        try
        {
            return Names(folder).Contains(name, StringComparer.Ordinal);
        }
        catch (Exception exception) when (IsExpectedFileFailure(exception))
        {
            return false;
        }
    }

    /// <summary>Every name in a folder, hidden ones included; an unreadable folder is an error, not an empty one.</summary>
    private static FileSystemEnumerable<string> Names(string path) =>
        new(path, (ref FileSystemEntry entry) => entry.FileName.ToString(), new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
        });

    private static string? IdentityOf(FileStat stat) =>
        stat.Number is { } number ? string.Create(CultureInfo.InvariantCulture, $"{DeviceOf(stat)}:{number:x}") : null;

    private static string DeviceOf(FileStat stat) => stat.Device.ToString("x", CultureInfo.InvariantCulture);

    private static bool IsExpectedFileFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
