using Cinomni.Kernel.Messaging;

namespace Cinomni.Import.Contracts;

/// <summary>Stable registered names of the integration events about library folders.</summary>
public static class LibraryFolderEventNames
{
    public const string LibraryFileAdopted = "import.library-file-adopted";
    public const string LibraryFileReplaced = "import.library-file-replaced";
    public const string LibraryFileMissing = "import.library-file-missing";
    public const string LibraryFileForgotten = "import.library-file-forgotten";
}

/// <summary>
/// A file that was already on the disk is now part of the library. Library registers the asset, Catalog
/// marks the work or its episodes available and Monitoring stops looking for them.
/// <para>
/// Not <see cref="MediaAvailable"/>, on purpose: nothing was acquired. Acquisition has no goal to close
/// and Notifications has nothing to announce, and adopting a thousand files must not say a thousand
/// times that something new arrived.
/// </para>
/// </summary>
/// <param name="UnitIds">The work id for a film, the episode ids for a series file.</param>
/// <param name="Revision">
/// Counts what has happened to the file behind this asset. It is part of the key, because the same asset
/// can go missing and come back many times and a key is only good once; and Library keeps the last one it
/// applied, so an event that arrives late or twice changes nothing.
/// </param>
public sealed record LibraryFileAdopted(
    Guid AssetId,
    Guid WorkId,
    IReadOnlyList<Guid> UnitIds,
    string FullPath,
    long Size,
    MediaInfo MediaInfo,
    int Revision,
    int? SeasonNumber = null,
    IReadOnlyList<int>? EpisodeNumbers = null,
    ReleaseQualityInfo? Quality = null,
    string? Edition = null,
    LibraryFileOrigin Origin = LibraryFileOrigin.Adopted) : DomainEvent
{
    public override string IdempotencyKey => $"library-file-adopted:{AssetId}:{Revision}";
}

/// <summary>
/// The file behind an asset is a different one, or is back: its content changed, the administrator chose
/// another copy, or a missing file returned. The asset keeps its id, and with it everybody's progress.
/// </summary>
public sealed record LibraryFileReplaced(
    Guid AssetId,
    Guid WorkId,
    IReadOnlyList<Guid> UnitIds,
    string FullPath,
    long Size,
    MediaInfo MediaInfo,
    int Revision,
    ReleaseQualityInfo? Quality = null,
    string? Edition = null,
    LibraryFileOrigin Origin = LibraryFileOrigin.Adopted) : DomainEvent
{
    public override string IdempotencyKey => $"library-file-replaced:{AssetId}:{Revision}";
}

/// <summary>
/// The disk no longer has the file behind an asset, in a folder that was otherwise there to be read.
/// Library stops offering it and Catalog counts again. Monitoring is not told: a file somebody took away
/// is not a request to download it.
/// </summary>
public sealed record LibraryFileMissing(Guid AssetId, Guid WorkId, string FullPath, int Revision) : DomainEvent
{
    public override string IdempotencyKey => $"library-file-missing:{AssetId}:{Revision}";
}

/// <summary>
/// The administrator removed the folder an asset's file is in, or said the file is something else. The
/// asset leaves the library; the file stays exactly where it is.
/// </summary>
public sealed record LibraryFileForgotten(Guid AssetId, Guid WorkId, string FullPath, int Revision) : DomainEvent
{
    public override string IdempotencyKey => $"library-file-forgotten:{AssetId}:{Revision}";
}
