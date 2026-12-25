using Cinomni.Import.Contracts;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>The expected failures of the library folders. The codes are part of the HTTP surface.</summary>
public static class LibraryFolderErrors
{
    public static readonly Error PathRequired =
        new("import.library_path_required", "Name the folder that holds the films or series.");

    public static readonly Error PathNotAbsolute =
        new("import.library_path_not_absolute", "Write the whole path of the folder, starting with '/', as the server sees it.");

    public static readonly Error PathTooLong =
        new("import.library_path_too_long", "The path of the folder is too long.");

    public static readonly Error SystemFolder =
        new("import.library_path_system", "That is a folder of the system, not of a library. Choose the folder that holds the films or series.");

    public static readonly Error NotAFolder =
        new("import.library_path_not_a_folder", "That path is a file. Choose the folder it is in.");

    public static readonly Error FolderNotReadable =
        new("import.library_path_not_readable",
            "The folder is there, but Cinomni may not read it. Give the account Cinomni runs as permission to read it and everything in it.");

    public static readonly Error OverlapsLibrary =
        new("import.library_path_in_library",
            "That folder is, holds or lies inside the library Cinomni manages, which is already scanned. Choose a folder outside it.");

    public static readonly Error CarriesLibraryMark =
        new("import.library_path_in_library",
            "That folder is the library Cinomni manages, or holds it: its mark is there. Choose a folder outside it. "
            + "If it is a copy of the library, delete the file .cinomni-library from the copy first.");

    public static readonly Error LibraryNotWritable =
        new("import.library_not_writable",
            "The library folder cannot be written to. Give the account Cinomni runs as permission to write in it, and check its disk.");

    public static readonly Error RootNotFound =
        new("import.library_root_not_found", "There is no such library folder.");

    public static readonly Error ManagedRoot =
        new("import.library_root_managed", "This is the library Cinomni imports into. It comes from the configuration and cannot be removed.");

    public static readonly Error RootBeingRemoved =
        new("import.library_root_removing", "This folder is being removed.");

    public static readonly Error ScanNotFound =
        new("import.library_scan_not_found", "There is no such scan.");

    public static readonly Error ScanFinished =
        new("import.library_scan_finished", "The scan has already finished.");

    public static readonly Error ScanActive =
        new("import.library_scan_active", "A scan of this folder is under way. Wait for it to finish or cancel it.");

    public static readonly Error NothingToConfirm =
        new("import.library_nothing_to_confirm", "The last scan of this folder did not ask to confirm any missing file.");

    public static readonly Error FileNotFound =
        new("import.library_file_not_found", "There is no such file. A scan may have found that it is gone.");

    public static readonly Error FilesRequired =
        new("import.library_files_required", "Choose at least one file.");

    public static readonly Error TooManyFiles =
        new("import.library_too_many_files", "Too many files at once. Choose fewer.");

    public static readonly Error FileBusy =
        new("import.library_file_busy", "The file was being changed at the same time. Try again.");

    public static readonly Error UnknownTitle =
        new("import.library_unknown_title", "No title has that id.");

    public static readonly Error TitleRequired =
        new("import.library_title_required", "Choose a title: one of the library, or one a provider knows.");

    public static readonly Error ProviderUnavailable =
        new("import.library_provider_unavailable", "The metadata provider did not answer, so the title could not be checked. Try again later.");

    public static readonly Error EpisodesForOneFile =
        new("import.library_episodes_for_one_file", "Season and episodes can only be given for one file at a time.");

    public static readonly Error EpisodesInvalid =
        new("import.library_episodes_invalid", "Give the season and at least one episode number of the file.");

    public static readonly Error YearInvalid =
        new("import.library_year_invalid", "Give the year the title came out, as four digits, or leave it empty.");

    public static readonly Error TitleTooLong =
        new("import.library_title_too_long", "That title is too long.");

    public static readonly Error EpisodesRequired =
        new("import.library_episodes_required", "The name of this file does not say which episode it is. Give the season and the episode.");

    public static readonly Error NeedsAnswer =
        new("import.library_file_needs_answer", "It is not certain what this file is. Choose its title first.");

    public static readonly Error NotLeftOut =
        new("import.library_file_not_left_out", "This file was not left out.");

    public static readonly Error NotACopy =
        new("import.library_file_not_a_copy", "This file is not an extra copy of something the library plays.");

    public static Error NotAdoptable(LibraryFileState state) => new("import.library_file_not_adoptable", state switch
    {
        LibraryFileState.Registered => "This file is in the library already.",
        LibraryFileState.Adopting => "This file is being added already.",
        LibraryFileState.Duplicate => "The library already plays another copy. Use this one instead if you prefer it.",
        LibraryFileState.Ignored => "This file was left out. Take it back into account first.",
        LibraryFileState.Missing => "The file is not on the disk.",
        LibraryFileState.Failed => "The file could not be read as a video.",
        _ => "This file cannot be added as it is.",
    });

    public static Error NotMatchable(LibraryFileState state) => new("import.library_file_not_matchable", state switch
    {
        LibraryFileState.Registered => "This file is in the library. Correct its title instead.",
        LibraryFileState.Adopting => "This file is being added to the library.",
        LibraryFileState.Ignored => "This file was left out. Take it back into account first.",
        LibraryFileState.Missing => "The file is not on the disk.",
        _ => "This file cannot be identified again as it is.",
    });

    public static Error FolderNotFound(string adoptionBase) =>
        new("import.library_path_not_found",
            "Cinomni cannot see that folder. In a container only mounted folders exist: mount it, read-only, "
            + $"under {adoptionBase} and use the path it has there.");

    public static Error OverlapsReserved(string purpose) =>
        new("import.library_path_reserved",
            $"That folder is, holds or lies inside the folder Cinomni uses for its {purpose}, where it deletes files by itself. Choose another.");

    public static Error OverlapsRoot(string name) =>
        new("import.library_path_already_added", $"That folder is, holds or lies inside \"{name}\", which is already added.");
}
