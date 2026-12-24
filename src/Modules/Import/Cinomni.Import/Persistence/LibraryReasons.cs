namespace Cinomni.Import.Persistence;

/// <summary>
/// The machine-readable reasons stored on a library file or a scan. They cross HTTP as they are, so one
/// that has shipped is never renamed.
/// </summary>
public static class LibraryReasons
{
    // -- scans ------------------------------------------------------------------------------------
    public const string RootUnavailable = "root_unavailable";
    public const string MissingNeedsConfirmation = "missing_needs_confirmation";
    public const string TooManyFiles = "too_many_files";
    public const string Interrupted = "interrupted_too_often";
    public const string ScanError = "scan_error";

    // -- a file that waits for a person -----------------------------------------------------------
    public const string NoTitle = "no_title";
    public const string NoYear = "no_year";
    public const string YearDiffers = "year_differs";
    public const string TitleDiffers = "title_differs";
    public const string SeveralCandidates = "several_candidates";
    public const string NoCandidate = "no_candidate";
    public const string NamesDisagree = "names_disagree";
    public const string ConflictingIds = "conflicting_ids";
    public const string UnknownId = "unknown_id";
    public const string SplitFile = "split_file";
    public const string EpisodeUnknown = "episode_unknown";
    public const string EpisodesOverlap = "episodes_overlap";
    public const string StructureUnavailable = "structure_unavailable";
    public const string CatalogRefused = "catalog_refused";

    // -- a file that waits for something to work again --------------------------------------------
    public const string NoProvider = "no_provider";
    public const string ProviderUnavailable = "provider_unavailable";

    // -- extra copies -----------------------------------------------------------------------------
    public const string ExtraCopy = "extra_copy";
    public const string Replaced = "replaced";

    // -- left out ---------------------------------------------------------------------------------
    public const string LeftOut = "left_out";
    public const string WorkRemoved = "work_removed";

    // -- gone -------------------------------------------------------------------------------------
    public const string FileGone = "file_gone";

    // -- unreadable -------------------------------------------------------------------------------
    public const string NotReadable = "not_readable";
    public const string NotVideo = "not_a_video";
    public const string ProbeFailed = "probe_failed";
    public const string ProbeTimedOut = "probe_timed_out";
    public const string ProbeUnavailable = "probe_unavailable";
    public const string PathTooLong = "path_too_long";
    public const string UnreadableName = "unreadable_name";

    /// <summary>
    /// Reasons that say nothing about the file: the next scan tries again by itself, without reading an
    /// unchanged file a second time where it is only the identification that is owed.
    /// </summary>
    public static bool IsTransient(string? reason) =>
        reason is NoProvider or ProviderUnavailable or NotReadable or ProbeUnavailable or ProbeTimedOut;
}
