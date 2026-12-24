using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>What a path of a scan turned out to be against what is on record.</summary>
public enum FindingKind
{
    New = 1,

    /// <summary>Same size and time as last time: not opened, not identified again, nothing written.</summary>
    Unchanged = 2,

    Changed = 3,

    /// <summary>Unchanged, but the reason it was not identified was not the file's: asked again.</summary>
    Unidentified = 4,

    /// <summary>It was missing and is back.</summary>
    Returned = 5,

    /// <summary>The library plays it already, usually because Cinomni imported it.</summary>
    Recognised = 6,

    /// <summary>A second name of a file that has one already.</summary>
    OtherName = 7,

    /// <summary>In the managed library and too recent: an import or a copy may still be writing it.</summary>
    Settling = 8,

    /// <summary>Too small to be a film or an episode.</summary>
    Tiny = 9,

    /// <summary>It is there and cannot be opened.</summary>
    Unreadable = 10,

    /// <summary>An import put it there, and it is not what the library plays any more.</summary>
    LetGo = 11,
}

/// <summary>What the library makes of the asset a registered file is behind.</summary>
public enum AssetStanding
{
    InUse = 1,

    /// <summary>Another file serves its units now, an import's as a rule.</summary>
    Replaced = 2,

    /// <summary>The title was removed from the library.</summary>
    Removed = 3,

    /// <summary>The library believes this file is gone, and here it is.</summary>
    BelievedMissing = 4,

    /// <summary>The library looks for this file where its folder was before.</summary>
    LeftBehind = 5,
}

/// <summary>
/// One path on its way through a scan: what the walk saw, the row it belongs to, and what was read and
/// concluded before anything is saved.
/// </summary>
public sealed class LibraryFinding(LibraryEntry entry, string fullPath, FindingKind kind, LibraryFile? row = null)
{
    public LibraryEntry Entry { get; } = entry;

    public string FullPath { get; } = fullPath;

    public FindingKind Kind { get; set; } = kind;

    /// <summary>The row as it was read, detached. Attached again, with its version, when the batch is saved.</summary>
    public LibraryFile? Row { get; set; } = row;

    public bool IsMoved { get; set; }

    /// <summary>What the library holds at this path.</summary>
    public TrackedMediaFile? Held { get; set; }

    /// <summary>The title <see cref="Held"/> is of, for a file that is let go of; null when it was removed.</summary>
    public WorkSummary? HeldWork { get; set; }

    /// <summary>What the library holds for the row's own asset.</summary>
    public TrackedMediaFile? Asset { get; init; }

    /// <summary>
    /// The path the library still plays the file from, when nothing is there any more: the folder itself was
    /// moved, and the file came along. Null when the library has it right.
    /// </summary>
    public string? LeftBehindAt { get; set; }

    public AssetStanding Standing => Asset switch
    {
        // Not registered there yet, or something said about it is still on its way: not a disagreement.
        null => AssetStanding.InUse,
        { } asset when asset.FileRevision < Row!.AssetRevision => AssetStanding.InUse,
        { State: MediaAssetState.Upgraded } => AssetStanding.Replaced,
        { State: MediaAssetState.Removed } => AssetStanding.Removed,
        { State: MediaAssetState.Missing } => AssetStanding.BelievedMissing,
        _ when LeftBehindAt is not null => AssetStanding.LeftBehind,
        _ => AssetStanding.InUse,
    };

    public LibraryPathReading? Name { get; set; }

    public LibraryFileInspection? Inspection { get; set; }

    /// <summary>Whose the file turned out to be; null when that was not in question.</summary>
    public LibraryFileOrigin? Origin { get; set; }

    /// <summary>A new identification; null when the one on record stands.</summary>
    public LibraryMatch? Match { get; set; }

    public bool NeedsReading =>
        Kind is FindingKind.New or FindingKind.Changed or FindingKind.Returned or FindingKind.Recognised
        // A registered file that moved has to be described to the library again, media included.
        || (Kind == FindingKind.Unchanged && IsMoved && Row is { State: LibraryFileState.Registered, MediaInfoJson: null })
        || (Kind == FindingKind.Unchanged && Row is { State: LibraryFileState.Registered, MediaInfoJson: null } && Asset?.State == MediaAssetState.Missing);
}
