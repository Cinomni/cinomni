namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// The bounds of scanning and adopting library folders. They are deployment facts, read once at startup;
/// how often folders are scanned is a live setting of its own (<see cref="LibraryScanOptions"/>).
/// </summary>
public sealed class LibraryFolderOptions
{
    /// <summary>
    /// Where a packaged installation mounts folders to adopt. Its first level is what the console
    /// suggests; it is not a limit on what may be added.
    /// </summary>
    public string AdoptionBase { get; set; } = "/media";

    /// <summary>Most media files one folder may hold. Past it the scan stops and says so.</summary>
    public int MaxFiles { get; set; } = 200_000;

    /// <summary>How many folders deep a scan goes.</summary>
    public int MaxDepth { get; set; } = 32;

    /// <summary>
    /// How long a file in the managed library must have been left alone before a scan looks at it: an
    /// import or a copy may still be writing it.
    /// </summary>
    public TimeSpan SettleTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Longest full path, in bytes. What the library stores and the disk accepts both end near here.</summary>
    internal int MaxPathBytes { get; set; } = 2000;

    /// <summary>Most entries one directory may have before the walk calls it hostile.</summary>
    internal int MaxEntriesPerFolder { get; set; } = 500_000;

    /// <summary>Files handled between two saves. A cancelled scan stops within one of these.</summary>
    internal int BatchSize { get; set; } = 50;

    /// <summary>How many files are analysed at once.</summary>
    internal int ParallelProbes { get; set; } = 2;

    internal int MaxNfoBytes { get; set; } = 256 * 1024;

    /// <summary>Finished scans kept per folder.</summary>
    internal int ScansKept { get; set; } = 30;

    /// <summary>
    /// A scan stops to ask when more than this many files, and more than <see cref="MassLossShare"/> of
    /// the folder's, are gone at once.
    /// </summary>
    internal int MassLossFloor { get; set; } = 10;

    internal double MassLossShare { get; set; } = 0.20;

    /// <summary>
    /// Refuses values no scan could work with. Stopping at startup says which one it is; a scan that finds
    /// too many files in every folder would not.
    /// </summary>
    public void Validate()
    {
        Require(MaxFiles > 0, "Import:LibraryFolders:MaxFiles", "at least 1");
        Require(MaxDepth > 0, "Import:LibraryFolders:MaxDepth", "at least 1");
        Require(SettleTime >= TimeSpan.Zero, "Import:LibraryFolders:SettleTime", "zero or longer");
        // Rooted, not fully qualified: the default is a container's path, and a development host on Windows, where it
        // has no drive, has to start all the same. There is simply nothing to suggest from it.
        Require(Path.IsPathRooted(AdoptionBase), "Import:AdoptionBase", "an absolute path");
    }

    private static void Require(bool isUsable, string key, string expected)
    {
        if (!isUsable)
        {
            throw new InvalidOperationException($"{key} has to be {expected}.");
        }
    }
}
