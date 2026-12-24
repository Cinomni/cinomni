using Cinomni.Import.Contracts;
using Cinomni.Kernel.Results;

namespace Cinomni.Import.Application;

/// <summary>Why an administrator's action on an import was refused. The codes cross HTTP, so they are never renamed.</summary>
public static class ImportErrors
{
    public static readonly Error NotFound = new("import.not_found", "There is no such import.");

    public static readonly Error NothingToRematch = new(
        "import.nothing_to_rematch", "Every file of this import is already in the library, or it never found any.");

    public static readonly Error FilesDeleted = new(
        "import.files_deleted", "This import was discarded together with its files, so there is nothing left to import.");

    public static readonly Error NoFiles = new("import.no_files", "Say what at least one file is.");

    public static readonly Error UnknownFile = new(
        "import.unknown_file", "One of the files is not part of this import, or it is already in the library.");

    public static readonly Error UnknownTitle = new(
        "import.unknown_title", "The title this import is for is no longer in the catalog.");

    public static readonly Error InvalidUnits = new(
        "import.invalid_units",
        "A file must be the film this import is for, or one or more episodes of one season of its series.");

    public static readonly Error RepeatedUnits = new(
        "import.repeated_units", "Two files cannot be the same film or episode.");

    public static Error NotPossible(ImportJobState state) => state is ImportJobState.Registered
        ? new Error("import.already_imported", "This import already finished. Remove its files from the library instead.")
        : new Error("import.in_progress", "This import is running. Try again in a moment.");
}
