namespace Cinomni.Import.Contracts;

/// <summary>
/// Who put a library file where it is. <see cref="Adopted"/> means a person did, before or beside
/// Cinomni, and nothing in Cinomni may move, rename, write or delete it. Persisted as text, so members
/// are only ever appended with an explicit value.
/// </summary>
public enum LibraryFileOrigin
{
    /// <summary>Import landed it from a download, so Cinomni may recycle, rename and delete it.</summary>
    Imported = 1,

    /// <summary>It was already on the disk; Cinomni only reads it.</summary>
    Adopted = 2,
}

/// <summary>What a folder of media files is to Cinomni.</summary>
public enum LibraryRootKind
{
    /// <summary>The configured library Cinomni imports into. It comes from the configuration and cannot be removed.</summary>
    Managed = 1,

    /// <summary>A folder somebody already had. Always read-only.</summary>
    Adopted = 2,
}

/// <summary>What started a scan.</summary>
public enum LibraryScanTrigger
{
    Manual = 1,
    Scheduled = 2,
}

/// <summary>The lifecycle of a scan. The last three are terminal.</summary>
public enum LibraryScanState
{
    Queued = 1,
    Running = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5,
}

/// <summary>
/// Why a scan left an entry of a folder out, in the order a person looking for a film would ask. Persisted as
/// text, so members are only ever appended with an explicit value.
/// </summary>
public enum LibrarySkipReason
{
    /// <summary>A video too small to be a film or an episode.</summary>
    TooSmall = 1,

    /// <summary>A video that was still being written or had just arrived. The next scan looks at it.</summary>
    Settling = 2,

    /// <summary>A sample, a trailer or another extra, by the name of the file.</summary>
    ExtraFile = 3,

    /// <summary>A folder of extras, samples or subtitles, by its whole name.</summary>
    ExtraFolder = 4,

    /// <summary>A second name of a file that is already counted.</summary>
    OtherName = 5,

    /// <summary>A symbolic link, which is never followed.</summary>
    Link = 6,

    /// <summary>A folder deeper than a scan goes.</summary>
    TooDeep = 7,

    /// <summary>A folder Cinomni keeps for itself: downloads, caches or the recycle folder.</summary>
    ReservedFolder = 8,

    /// <summary>A folder the filesystem or a storage appliance keeps for itself.</summary>
    SystemFolder = 9,

    /// <summary>A name that starts with a dot.</summary>
    Hidden = 10,

    /// <summary>A download that is not finished, by its extension.</summary>
    PartialDownload = 11,

    /// <summary>Not a video by its extension: subtitles, pictures, notes.</summary>
    NotVideo = 12,

    /// <summary>Neither a file, a folder nor a link: a socket or a device.</summary>
    SpecialFile = 13,
}

/// <summary>What a running scan is doing.</summary>
public enum LibraryScanPhase
{
    Waiting = 1,

    /// <summary>Walking the folder: comparing, probing and identifying its files.</summary>
    Reading = 2,

    /// <summary>Looking for files the library knows and the disk no longer has.</summary>
    Reconciling = 3,

    Done = 4,
}

/// <summary>
/// What Cinomni knows about one file of a library folder. <c>LibraryFile</c> holds the only table of
/// legal transitions.
/// </summary>
public enum LibraryFileState
{
    /// <summary>Identified with confidence and not in the library yet.</summary>
    Matched = 1,

    /// <summary>A person has to say what it is, or the reason it waits for has to go away.</summary>
    NeedsReview = 2,

    /// <summary>Accepted; waiting for its work or its episodes to exist.</summary>
    Adopting = 3,

    /// <summary>In the library and playable.</summary>
    Registered = 4,

    /// <summary>Another copy or edition of something the library already plays.</summary>
    Duplicate = 5,

    /// <summary>An administrator said to leave it out, or removed its title.</summary>
    Ignored = 6,

    /// <summary>It was here and the disk no longer has it.</summary>
    Missing = 7,

    /// <summary>It could not be read as a video.</summary>
    Failed = 8,
}

/// <summary>Whether a file is a film or episodes of a series, as its name and folders say.</summary>
public enum LibraryFileKind
{
    Movie = 1,
    Series = 2,
}

/// <summary>Where a file's identification came from.</summary>
public enum LibraryMatchSource
{
    None = 0,

    /// <summary>An administrator chose it, for this file or for another of the same title in the folder.</summary>
    Administrator = 1,

    /// <summary>A provider id written in the name of the file or of its folder.</summary>
    NameId = 2,

    /// <summary>A provider id in the .nfo beside the file.</summary>
    NfoId = 3,

    /// <summary>A title and year the catalogue already has.</summary>
    Catalog = 4,

    /// <summary>A provider search.</summary>
    Provider = 5,

    /// <summary>The file name alone: nobody could confirm it.</summary>
    FileName = 6,

    /// <summary>Import landed the file, so what it is was never in question.</summary>
    Import = 7,
}

/// <summary>Whether an identification may be accepted without a person looking at it.</summary>
public enum LibraryMatchConfidence
{
    None = 0,
    Low = 1,
    High = 2,
}

/// <summary>How an extra copy differs from the one the library plays.</summary>
public enum LibraryDuplicateKind
{
    SameContent = 1,
    OtherQuality = 2,
    OtherEdition = 3,

    /// <summary>It shares some episodes with other files, and not all of them.</summary>
    OtherEpisodes = 4,
}

/// <summary>
/// Reads the platform still needs an answer to: whether a file belongs to somebody else and so must
/// never be moved, renamed or deleted, however a caller came by its path.
/// </summary>
public interface IAdoptedFiles
{
    /// <summary>
    /// True when <paramref name="fullPath"/> lies in an adopted folder, or is a file somebody put into
    /// the managed library by hand, in the place of an imported one included.
    /// </summary>
    Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same for a file that is about to be set aside. <paramref name="playedUntilNow"/> is the asset that was
    /// played from there until a better file took over, which says that its file may have been renamed since it
    /// was imported.
    /// </summary>
    Task<bool> IsProtectedAsync(string fullPath, Guid playedUntilNow, CancellationToken cancellationToken = default) =>
        IsProtectedAsync(fullPath, cancellationToken);

    /// <summary>
    /// The same for a file that is about to be deleted. <paramref name="knownAs"/> are the assets it was to the
    /// library: in a library that was moved, an import's file is where nobody has it on record yet.
    /// </summary>
    Task<bool> IsProtectedAsync(string fullPath, IReadOnlyCollection<Guid> knownAs, CancellationToken cancellationToken = default) =>
        IsProtectedAsync(fullPath, cancellationToken);

    /// <summary>
    /// Whether the configured library is there and is the one on record, so that files may be written to it. It
    /// is not while its disk is away, when what is at its path is an empty folder or another disk.
    /// </summary>
    Task<bool> IsLibraryInPlaceAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}
