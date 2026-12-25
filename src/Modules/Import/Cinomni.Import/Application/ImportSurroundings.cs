using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Storage;

namespace Cinomni.Import.Application;

/// <summary>
/// Whether the two folders an import works between can be believed right now: the library it lands in and
/// the staging area it reads from. Asked before anything is read or written, because every answer about a
/// file is wrong while the disk it is on is away — the library looks new, and the download looks lost.
/// </summary>
public sealed class ImportSurroundings(
    IImportFileSystem fileSystem,
    IStorageGuard storage,
    IManagedLibrary managedLibrary,
    ImportOptions options)
{
    private static readonly Failure LibraryUnavailable = Outside(
        ImportReasons.LibraryUnavailable, "The library folder cannot be reached. Its disk may not be mounted.");

    private static readonly Failure StagingUnavailable = Outside(
        ImportReasons.StagingUnavailable, "The folder downloads finish in cannot be reached. Its disk may not be mounted.");

    private static readonly Failure StagedFilesGone = Outside(
        ImportReasons.StagedFilesGone, "The files of this download are no longer in the downloads folder.");

    /// <summary>Said when the library disk takes no more files, whoever found out.</summary>
    internal static readonly Failure StorageLow = Outside(
        ImportReasons.StorageLow, "The library disk does not have enough free space.");

    /// <summary>What keeps a download from being imported now, or null when nothing does.</summary>
    public async Task<Failure?> FindObstacleAsync(string contentPath, CancellationToken cancellationToken = default)
    {
        // First, and whoever asked for this import: nothing may be written to a library that is not Cinomni's,
        // nor to the empty folder its disk is mounted on.
        if (await managedLibrary.FindProblemAsync(cancellationToken) is { } problem)
        {
            return problem;
        }

        var libraryVerdict = storage.Check(StorageArea.Library);
        if (libraryVerdict.Reason == StorageReasons.Missing || !fileSystem.RootAccessible(options.LibraryRoot))
        {
            return LibraryUnavailable;
        }

        if (FindStagingObstacle(contentPath) is { } obstacle)
        {
            return obstacle;
        }

        // Below the floor is no obstacle here: a hard link needs no room, and a copy asks for its own bytes
        // before it is made.
        return null;
    }

    private Failure? FindStagingObstacle(string contentPath)
    {
        var hasRoot = options.StagingRoot.Length > 0;
        if (storage.Check(StorageArea.Staging).Reason == StorageReasons.Missing
            || (hasRoot && !fileSystem.RootAccessible(options.StagingRoot)))
        {
            return StagingUnavailable;
        }

        if (fileSystem.DirectoryExists(contentPath) || fileSystem.FileExists(contentPath))
        {
            return null;
        }

        return hasRoot && fileSystem.RootIsEmpty(options.StagingRoot) ? StagingUnavailable : StagedFilesGone;
    }

    private static Failure Outside(string code, string reason) => new(reason, FailureClass.Environment, code);
}
