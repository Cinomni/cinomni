using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>
/// A folder whose files the library keeps track of: the configured library, or one somebody already had.
/// An adopted folder is read-only by definition, so there is no column that says otherwise.
/// </summary>
public sealed class LibraryRoot
{
    public const int NameMaxLength = 100;
    public const int PathMaxLength = 1024;

    public Guid Id { get; init; }

    public string Name { get; private set; } = string.Empty;

    /// <summary>Canonical absolute path, without a trailing separator.</summary>
    public string Path { get; private set; } = string.Empty;

    public LibraryRootKind Kind { get; init; }

    /// <summary>
    /// What the mark in the folder has to say for it to be the library. Only on the library, and null until it
    /// has been marked. It names the library and not the folder: a library that is moved keeps it.
    /// </summary>
    public Guid? MarkId { get; private set; }

    /// <summary>Whether the periodic scan includes it. A scan asked for by hand always runs.</summary>
    public bool Enabled { get; private set; } = true;

    /// <summary>
    /// Whether a later scan registers new files it identified with confidence. The first scan never does:
    /// it is the preview the administrator reads before anything enters the library.
    /// </summary>
    public bool AutoAdopt { get; private set; }

    /// <summary>
    /// When the administrator asked for the folder to be forgotten. The worker then retires its files from
    /// the library in batches and deletes this row last, so an interruption resumes instead of leaving
    /// assets nobody tracks.
    /// </summary>
    public DateTimeOffset? RemovalRequestedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static LibraryRoot Create(LibraryRootKind kind, string name, string path, bool autoAdopt, DateTimeOffset now) => new()
    {
        Id = Uuid7.New(),
        Kind = kind,
        Name = Text.Truncate(name.Trim(), NameMaxLength)!,
        Path = path,
        AutoAdopt = autoAdopt,
        CreatedAt = now,
        UpdatedAt = now,
    };

    public void Update(string? name, bool? enabled, bool? autoAdopt, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            Name = Text.Truncate(name.Trim(), NameMaxLength)!;
        }

        Enabled = enabled ?? Enabled;
        AutoAdopt = autoAdopt ?? AutoAdopt;
        UpdatedAt = now;
    }

    /// <summary>
    /// The configured library moved. Only the managed root's path ever changes, and the mark it had is that of
    /// the folder it leaves.
    /// </summary>
    public bool FollowConfiguration(string path, DateTimeOffset now)
    {
        if (Kind != LibraryRootKind.Managed || Path == path)
        {
            return false;
        }

        Path = path;
        MarkId = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>The library is the folder with this mark from now on.</summary>
    public void Recognise(Guid mark, DateTimeOffset now)
    {
        if (Kind != LibraryRootKind.Managed)
        {
            throw new InvalidOperationException("Only the library is marked.");
        }

        MarkId = mark;
        UpdatedAt = now;
    }

    public void RequestRemoval(DateTimeOffset now)
    {
        RemovalRequestedAt ??= now;
        Enabled = false;
        UpdatedAt = now;
    }

    /// <summary>The absolute path of one of this folder's files.</summary>
    public string FullPathOf(string relativePath) => System.IO.Path.Combine(Path, relativePath);

    /// <summary>How this folder's records name a file inside it.</summary>
    public string RelativePathOf(string fullPath) =>
        System.IO.Path.GetRelativePath(Path, fullPath).Replace(System.IO.Path.DirectorySeparatorChar, '/');
}
