using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Compares the library of the configuration with the folders on record. It is safe to write to when it shares
/// nothing with an adopted folder and is the one on record as the library, which is what a folder is compared
/// with before it is adopted. So two processes with different configurations cannot each believe that the same
/// folder is theirs to write to or to leave alone.
/// </summary>
public sealed class ManagedLibrary(
    ImportDbContext dbContext,
    ImportOptions options,
    ManagedLibraryStatus status,
    TimeProvider clock,
    ILogger<ManagedLibrary> logger) : IManagedLibrary
{
    private static readonly Failure NotOnRecord = new(
        "The configured library is not the one on record: another Cinomni that uses the same database has a different one. "
        + "Give both the same library folder in their configuration and restart them.",
        FailureClass.Environment,
        ImportReasons.LibraryConflict);

    /// <summary>The configured library as it is kept on record: absolute, without a trailing separator.</summary>
    public string ConfiguredPath => Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LibraryRoot));

    public async Task<Failure?> FindProblemAsync(CancellationToken cancellationToken = default)
    {
        var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        return Report(FindConflict(folders) ?? (IsOnRecord(folders) ? null : NotOnRecord));
    }

    /// <summary>
    /// Whether the configured library shares nothing with an adopted folder. For the start, which asks before
    /// anything is migrated: a database without the folders has none, and the library is not followed to where
    /// the configuration has it now until later.
    /// </summary>
    public async Task<bool> IsClearAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            return Report(FindConflict(folders)) is null;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.InvalidCatalogName)
        {
            return true;
        }
    }

    /// <summary>The adopted folder that the configured library is, holds or lies inside, as the reason not to write.</summary>
    internal Failure? FindConflict(IEnumerable<LibraryRoot> folders)
    {
        var adopted = folders.FirstOrDefault(folder =>
            folder.Kind == LibraryRootKind.Adopted && FolderOverlap.Between(folder.Path, options.LibraryRoot));
        return adopted is null
            ? null
            : new Failure(
                $"The configured library is, holds or lies inside the library folder \"{adopted.Name}\", where Cinomni never writes. "
                + $"Give the library a folder of its own in the server's configuration and restart, or remove \"{adopted.Name}\" from the library folders if it is to be the library.",
                FailureClass.Environment,
                ImportReasons.LibraryConflict);
    }

    /// <summary>Keeps the answer for the screens, and says it once in the log when it changes.</summary>
    internal Failure? Report(Failure? problem)
    {
        if (!status.Report(problem, clock.GetUtcNow()))
        {
            return problem;
        }

        if (problem is null)
        {
            logger.LogInformation("The configured library can be written to again.");
        }
        else
        {
            logger.LogError(
                "Nothing is written to the configured library {Path}: {Reason} Imports wait until then.", ConfiguredPath, problem.Reason);
        }

        return problem;
    }

    /// <summary>
    /// A library nobody has recorded yet has no rival: whoever adopts a folder compares it with the configured
    /// library as well.
    /// </summary>
    private bool IsOnRecord(List<LibraryRoot> folders) =>
        folders.Find(folder => folder.Kind == LibraryRootKind.Managed) is not { } library
        || string.Equals(library.Path, ConfiguredPath, PathGuard.Comparison);
}
