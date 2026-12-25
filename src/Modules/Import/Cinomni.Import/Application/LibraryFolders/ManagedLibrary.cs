using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>What the folder the configuration names is, as far as can be told from the folder itself.</summary>
internal enum LibraryStanding
{
    /// <summary>It is not there, or nobody can tell what is in it.</summary>
    Unreachable = 1,

    /// <summary>It is the library: it carries the mark that is on record, or the files that are.</summary>
    Library = 2,

    /// <summary>It has not been the library yet, and there is nothing on record that it should have.</summary>
    Unused = 3,

    /// <summary>
    /// There is a library on record, and nothing in this folder says that this is it. So does the folder look
    /// that a disk is mounted on while the disk is not.
    /// </summary>
    NotRecognised = 4,
}

/// <param name="Mark">The mark the folder carries, or null when it has none.</param>
internal sealed record LibraryJudgement(LibraryStanding Standing, Guid? Mark = null);

/// <summary>
/// Compares the library of the configuration with what is on record. It is safe to write to when it is the
/// library and nothing else: it shares nothing with an adopted folder, it is the one on record, which is what a
/// folder is compared with before it is adopted, and its volume is there.
/// <para>
/// That last one cannot be told from the path. A disk that is not mounted leaves an empty folder behind which
/// can be written to like any other, and whether it should have had something in it is not known once no title
/// is left. So the library is marked with a file of its own (<see cref="LibraryMark"/>) the first time it is
/// used, and nothing is written to a folder without that mark, unless the files on record are found in it or an
/// administrator says that it is the library from now on.
/// </para>
/// </summary>
public sealed class ManagedLibrary(
    ImportDbContext dbContext,
    ILibraryQuery library,
    IImportFileSystem fileSystem,
    ILibraryFileReader reader,
    ImportOptions options,
    ManagedLibraryStatus status,
    TimeProvider clock,
    ILogger<ManagedLibrary> logger) : IManagedLibrary
{
    /// <summary>How many of the files on record are looked for in a folder without the mark.</summary>
    private const int FilesLookedFor = 50;

    private const int MaxTries = 5;

    private static readonly Failure NotOnRecord = new(
        "The configured library is not the one on record: another Cinomni that uses the same database has a different one. "
        + "Give both the same library folder in their configuration and restart them.",
        FailureClass.Environment,
        ImportReasons.LibraryConflict);

    private static readonly Failure Unreachable = new(
        "The library folder cannot be reached. Its disk may not be mounted. "
        + "If the folder is gone for good, make it again and confirm it under Library folders.",
        FailureClass.Environment,
        ImportReasons.LibraryUnavailable);

    private static readonly Failure NotRecognised = new(
        "The library folder is not the one Cinomni has been using: its mark is not in it, and neither are the files on record. "
        + "That is how it looks while its disk is not mounted. Mount the disk, and everything goes on by itself. "
        + "If this folder is the library from now on, confirm it under Library folders.",
        FailureClass.Environment,
        ImportReasons.LibraryNotRecognised);

    private static readonly Failure CannotBeMarked = new(
        "The library folder cannot be written to. Check its permissions, and its disk.",
        FailureClass.Environment,
        ImportReasons.LibraryUnavailable);

    /// <summary>The configured library as it is kept on record: absolute, without a trailing separator.</summary>
    public string ConfiguredPath => Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.LibraryRoot));

    public async Task<Failure?> FindProblemAsync(CancellationToken cancellationToken = default)
    {
        for (var tries = 0; tries < MaxTries; tries++)
        {
            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            if (FindConflict(folders) is { } conflict)
            {
                return Report(conflict);
            }

            var onRecord = folders.Find(folder => folder.Kind == LibraryRootKind.Managed);
            var judgement = await JudgeAsync(onRecord, cancellationToken);
            if (ProblemOf(judgement) is { } problem)
            {
                return Report(problem);
            }

            // A library nobody has recorded yet has no rival: whoever adopts a folder compares it with the
            // configured library as well.
            if (onRecord is null || (IsConfigured(onRecord) && onRecord.MarkId is not null && onRecord.MarkId == judgement.Mark))
            {
                return Report(null);
            }

            if (!IsConfigured(onRecord))
            {
                return Report(NotOnRecord);
            }

            try
            {
                if (await TryMarkAsync(onRecord, judgement.Mark, cancellationToken))
                {
                    return Report(null);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "The library folder could not be marked.");
                return Report(CannotBeMarked);
            }
        }

        // Somebody else is changing the very same record every time. Whoever asked looks again.
        return Report(NotOnRecord);
    }

    /// <summary>
    /// Whether the start may write to the configured library to see whether it can be written to. It may not
    /// when it shares its folder with an adopted one, nor when it is not the library that is on record. For
    /// the start, which asks before anything is migrated: a database without the folders has none, and the
    /// library is not marked, or followed to where the configuration has it now, until later.
    /// </summary>
    public async Task<bool> IsClearAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            if (FindConflict(folders) is { } conflict)
            {
                Report(conflict);
                return false;
            }

            var onRecord = folders.Find(folder => folder.Kind == LibraryRootKind.Managed);
            var judgement = await JudgeAsync(onRecord, cancellationToken);

            // A folder that is not there is made by the start, as long as nothing is missing from it.
            var isMissed = judgement.Standing == LibraryStanding.Unreachable && await HasImportedAsync(onRecord, cancellationToken);
            return Report(judgement.Standing == LibraryStanding.Unreachable && !isMissed ? null : ProblemOf(judgement)) is null;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn
            or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.InvalidCatalogName)
        {
            return !await HasRecordsOfAnEarlierVersionAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Whether the database, not migrated yet, belongs to an installation that has imported something or keeps
    /// folders. Which folder is its library cannot be told before the migration, so the start leaves it alone
    /// this once: marking it, right after, shows as well whether it can be written to.
    /// </summary>
    private async Task<bool> HasRecordsOfAnEarlierVersionAsync(CancellationToken cancellationToken) =>
        await IsAnyAsync(dbContext.Matches.Where(match => match.State == ImportFileMatchState.Operated
            || match.State == ImportFileMatchState.Probed || match.State == ImportFileMatchState.Registered), cancellationToken)
        || await IsAnyAsync(dbContext.LibraryRoots, cancellationToken);

    /// <summary>False as well when that version had no such table.</summary>
    private static async Task<bool> IsAnyAsync<T>(IQueryable<T> rows, CancellationToken cancellationToken)
    {
        try
        {
            return await rows.AnyAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.InvalidCatalogName)
        {
            return false;
        }
    }

    /// <summary>What the configured folder is. It only looks.</summary>
    /// <param name="onRecord">The library on record, or null when there is none yet.</param>
    internal async Task<LibraryJudgement> JudgeAsync(LibraryRoot? onRecord, CancellationToken cancellationToken)
    {
        Guid? mark;
        try
        {
            if (!fileSystem.RootAccessible(ConfiguredPath))
            {
                return new LibraryJudgement(LibraryStanding.Unreachable);
            }

            mark = fileSystem.ReadLibraryMark(ConfiguredPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The library folder could not be looked at.");
            return new LibraryJudgement(LibraryStanding.Unreachable);
        }

        // A mark lies on the volume, so a volume with one is mounted. With none on record yet, it is what an
        // earlier installation left, or this one before it could write it down.
        if (mark is not null && (onRecord?.MarkId is not { } known || known == mark))
        {
            return new LibraryJudgement(LibraryStanding.Library, mark);
        }

        if (await HoldsFilesOnRecordAsync(onRecord, cancellationToken))
        {
            return new LibraryJudgement(LibraryStanding.Library, mark);
        }

        // A configuration that names another folder before anything was imported takes nothing from anybody.
        var isStart = onRecord?.MarkId is null || !IsConfigured(onRecord);
        return new LibraryJudgement(
            isStart && !await HasImportedAsync(onRecord, cancellationToken) ? LibraryStanding.Unused : LibraryStanding.NotRecognised, mark);
    }

    /// <summary>Why nothing may be written to a folder that was judged so, or null when it may.</summary>
    internal static Failure? ProblemOf(LibraryJudgement judgement) => judgement.Standing switch
    {
        LibraryStanding.Unreachable => Unreachable,
        LibraryStanding.NotRecognised => NotRecognised,
        _ => null,
    };

    /// <summary>
    /// Why the library on record is not taken to be the configured folder, which is another one, or null when it
    /// is: it holds the library, or nothing was ever imported.
    /// </summary>
    internal async Task<Failure?> FindReasonNotToMoveAsync(LibraryRoot onRecord, CancellationToken cancellationToken)
    {
        var judgement = await JudgeAsync(onRecord, cancellationToken);
        return judgement.Standing == LibraryStanding.Unreachable && !await HasImportedAsync(onRecord, cancellationToken)
            ? null
            : ProblemOf(judgement);
    }

    /// <summary>
    /// Marks the configured folder, or takes over the mark it has. For an administrator who says that it is the
    /// library: whatever is on record, a folder without a mark gets a new one, so that the library it replaces
    /// is not taken for this one when its disk comes back.
    /// </summary>
    internal Guid Claim()
    {
        if (fileSystem.ReadLibraryMark(ConfiguredPath) is { } mark)
        {
            return mark;
        }

        var id = Uuid7.New();
        return fileSystem.WriteLibraryMark(ConfiguredPath, id)
            ? id
            : fileSystem.ReadLibraryMark(ConfiguredPath) ?? throw new IOException("The mark of the library folder cannot be read.");
    }

    /// <summary>
    /// The same for a folder that turned out to be the library. False, and reported, when it cannot be written to.
    /// </summary>
    /// <param name="mark">Null when the folder is not there: it is marked once it is.</param>
    internal bool TryClaim(out Guid? mark)
    {
        mark = null;
        try
        {
            mark = fileSystem.RootAccessible(ConfiguredPath) ? Claim() : null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The library folder could not be marked.");
            Report(CannotBeMarked);
            return false;
        }
    }

    /// <summary>
    /// The adopted folder that the configured library is, holds or lies inside, as the reason not to write. The
    /// same folder can also be mounted twice, under names that have nothing in common. It is then the same
    /// folder of the same disk, and has the library's mark in it.
    /// </summary>
    internal Failure? FindConflict(IReadOnlyCollection<LibraryRoot> folders)
    {
        var mark = folders.FirstOrDefault(folder => folder.Kind == LibraryRootKind.Managed)?.MarkId;
        var adopted = folders.FirstOrDefault(folder => folder.Kind == LibraryRootKind.Adopted
            && (FolderOverlap.Between(folder.Path, options.LibraryRoot) || IsLibraryUnderAnotherName(folder.Path, mark)));
        return adopted is null
            ? null
            : new Failure(
                $"The configured library is, holds or lies inside the library folder \"{adopted.Name}\", where Cinomni never writes. "
                + $"Give the library a folder of its own in the server's configuration and restart, or remove \"{adopted.Name}\" from the library folders if it is to be the library.",
                FailureClass.Environment,
                ImportReasons.LibraryConflict);
    }

    private bool IsLibraryUnderAnotherName(string path, Guid? mark)
    {
        if (mark is null || reader.LookAtFolder(path) is not { Mark: { } found, Identity: { } identity } || found != mark)
        {
            return false;
        }

        return reader.LookAtFolder(ConfiguredPath).Identity == identity;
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

    internal bool IsConfigured(LibraryRoot folder) => string.Equals(folder.Path, ConfiguredPath, PathGuard.Comparison);

    /// <summary>False when the record or the folder was marked by somebody else meanwhile.</summary>
    private async Task<bool> TryMarkAsync(LibraryRoot onRecord, Guid? found, CancellationToken cancellationToken)
    {
        // Never the one on record again. The folder that has lost it may not be the only one that had it: when a
        // library is moved, its mark is easily left behind under the mount point of the new disk, and the two
        // could not be told apart.
        var mark = found ?? Uuid7.New();
        if (found is null && !fileSystem.WriteLibraryMark(ConfiguredPath, mark))
        {
            return false;
        }

        // Past the change tracker: whoever asks is in the middle of something else.
        var (id, path, previous) = (onRecord.Id, onRecord.Path, onRecord.MarkId);
        return await dbContext.LibraryRoots
            .Where(root => root.Id == id && root.Path == path && root.MarkId == previous)
            .ExecuteUpdateAsync(set => set.SetProperty(root => root.MarkId, mark), cancellationToken) == 1;
    }

    /// <summary>
    /// Whether the files the library plays are in the configured folder, where they are on record or, when the
    /// configuration moved the library, at the same place below its new folder. Most of them have to be: a few
    /// can have landed under the mount point while the disk was away.
    /// </summary>
    private async Task<bool> HoldsFilesOnRecordAsync(LibraryRoot? onRecord, CancellationToken cancellationToken)
    {
        string[] roots = onRecord is null || IsConfigured(onRecord) ? [ConfiguredPath] : [ConfiguredPath, onRecord.Path];
        var names = (await library.ListActiveVersionPathsAsync(cancellationToken))
            .Select(version => NameBelow(roots, version.FullPath))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var step = Math.Max(1, (names.Count + FilesLookedFor - 1) / FilesLookedFor);
        var sample = names.Where((_, index) => index % step == 0).ToList();
        return sample.Count(name => IsThere(Path.Combine(ConfiguredPath, name))) * 2 > sample.Count;
    }

    private static string? NameBelow(string[] roots, string fullPath)
    {
        foreach (var root in roots)
        {
            var folder = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(folder, PathGuard.Comparison))
            {
                return fullPath[folder.Length..];
            }
        }

        return null;
    }

    private bool IsThere(string path)
    {
        try
        {
            return fileSystem.Glance(path) is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether a file ever was in the library, whatever became of it and of its title.</summary>
    private async Task<bool> HasImportedAsync(LibraryRoot? onRecord, CancellationToken cancellationToken)
    {
        var id = onRecord?.Id;
        return await dbContext.Matches.AnyAsync(
                match => match.State == ImportFileMatchState.Operated || match.State == ImportFileMatchState.Probed
                    || match.State == ImportFileMatchState.Registered,
                cancellationToken)
            || (id is not null && await dbContext.LibraryFiles.AnyAsync(file => file.RootId == id, cancellationToken));
    }
}
