namespace Cinomni.Import.Contracts;

/// <summary>
/// The stable names of the reasons an import waits or fails for. They are stored on the job and cross
/// the event bus and HTTP as they are, so one that has shipped is never renamed.
/// </summary>
public static class ImportReasons
{
    // -- the environment: the job waits and tries again by itself --------------------------------

    /// <summary>The library folder cannot be reached: a disk that is not mounted, usually.</summary>
    public const string LibraryUnavailable = "import.library_unavailable";

    /// <summary>
    /// The configuration names a library that Cinomni may not write to: it shares its folder with an adopted
    /// one. Only a person can correct that, so it is waited for however long it takes.
    /// </summary>
    public const string LibraryConflict = "import.library_conflict";

    /// <summary>
    /// The folder at the library's path does not carry the library's mark, and the files on record are not in it:
    /// its disk is not mounted, or somebody chose another folder. Waited for however long it takes, because it
    /// ends when the disk is back or when an administrator says that this folder is the library.
    /// </summary>
    public const string LibraryNotRecognised = "import.library_not_recognised";

    /// <summary>The staging folder the downloads finish in cannot be reached.</summary>
    public const string StagingUnavailable = "import.staging_unavailable";

    /// <summary>The files of this download are no longer in the staging folder, although the folder is there.</summary>
    public const string StagedFilesGone = "import.staged_files_gone";

    /// <summary>Landing the files would leave the library disk below its reserve.</summary>
    public const string StorageLow = "import.storage_low";

    /// <summary>ffprobe could not be started or did not finish, so nothing is known about the file.</summary>
    public const string ProbeUnavailable = "import.probe_unavailable";

    /// <summary>A file could not be linked, copied or verified.</summary>
    public const string FileOperationFailed = "import.file_operation_failed";

    /// <summary>The import kept failing for a reason nobody anticipated.</summary>
    public const string ProcessingFailed = "import.processing_failed";

    /// <summary>The application stopped too many times in the middle of this import.</summary>
    public const string InterruptedTooOften = "import.interrupted_too_often";

    // -- the release: another one is looked for --------------------------------------------------

    /// <summary>The download holds no video file.</summary>
    public const string NoVideoFile = "import.no_video_file";

    /// <summary>The download finished somewhere outside the staging folder.</summary>
    public const string OutsideStaging = "import.outside_staging";

    /// <summary>No file could be tied to what the download was for.</summary>
    public const string NothingMatched = "import.nothing_matched";

    /// <summary>The import rules refused every file.</summary>
    public const string Rejected = "import.rejected";

    /// <summary>The files are not video, or are damaged.</summary>
    public const string UnreadableMedia = "import.unreadable_media";

    // -- nobody's fault --------------------------------------------------------------------------

    /// <summary>The goal this import was for moved on before the files landed.</summary>
    public const string GoalMovedOn = "import.goal_moved_on";

    /// <summary>An administrator discarded the import.</summary>
    public const string Discarded = "import.discarded";
}
