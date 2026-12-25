using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Problem">Why it could not be added right now, or null when it can.</param>
public sealed record LibraryFolderSuggestion(string Name, string Path, bool Added, Error? Problem);

/// <summary>Adds, changes and removes library folders.</summary>
public sealed class LibraryRootService(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryRootRules rules,
    ManagedLibrary library,
    LibraryScanService scans,
    LibraryFolderOptions options,
    ILibraryFileReader reader,
    IAdminAudit audit,
    TimeProvider clock)
{
    private const string ManagedName = "Cinomni library";

    private const int MaxSuggestions = 100;

    /// <summary>
    /// Held while the set of folders grows or the library moves. What may join it depends on every folder in
    /// it, so of two changes at once the second has to see the first.
    /// </summary>
    private const string FoldersLock = "import.library-folders";

    /// <summary>
    /// Makes the configured library one of the folders, or follows it when the configuration moved it.
    /// The paths of its files are relative, so a library mounted somewhere else is still the same one.
    /// </summary>
    /// <returns>
    /// False when it could not: the configuration names an adopted folder, one inside it or one that holds it,
    /// or another folder than before without anything of the library in it. The record is then left as it was: it
    /// still says which library was the last good one.
    /// </returns>
    public async Task<bool> EnsureManagedAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            if (library.FindConflict(folders) is { } conflict)
            {
                library.Report(conflict);
                return false;
            }

            var onRecord = folders.Find(folder => folder.Kind == LibraryRootKind.Managed);
            Guid? mark = null;
            if (onRecord is not null && !library.IsConfigured(onRecord))
            {
                if (await library.FindReasonNotToMoveAsync(onRecord, cancellationToken) is { } reason)
                {
                    library.Report(reason);
                    return false;
                }

                // Before its path is on record: what shows that it is the library is where its files are compared
                // with the folder they were in before, and nobody knows that one any more afterwards.
                if (!library.TryClaim(out mark))
                {
                    return false;
                }
            }

            LibraryRoot? moved = null;
            var now = clock.GetUtcNow();
            var isRecorded = await TryChangeAsync(
                folders,
                async token =>
                {
                    var managed = await dbContext.LibraryRoots.FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, token);
                    if (managed is null)
                    {
                        dbContext.LibraryRoots.Add(
                            LibraryRoot.Create(LibraryRootKind.Managed, ManagedName, library.ConfiguredPath, autoAdopt: false, now));
                    }
                    else if (managed.FollowConfiguration(library.ConfiguredPath, now))
                    {
                        moved = managed;
                        if (mark is { } claimed)
                        {
                            managed.Recognise(claimed, now);
                        }
                    }
                },
                cancellationToken);
            if (!isRecorded)
            {
                continue;
            }

            // Marks it the first time, and says so when its disk is away. It is the one on record either way.
            await library.FindProblemAsync(cancellationToken);
            if (moved is { Enabled: true })
            {
                // Whoever plays its files still has them where they were, and a scan is what corrects that.
                await scans.RequestAsync(moved.Id, LibraryScanTrigger.Scheduled, requestedBy: null, cancellationToken);
            }

            return true;
        }
    }

    /// <summary>
    /// Takes the configured folder for the library from now on, whatever is in it, because an administrator says
    /// so: the disk was replaced, or the library starts again somewhere else. The titles on record stay as they
    /// are; the scan this asks for finds out which of their files are gone, and asks before it believes it.
    /// </summary>
    /// <param name="actorId">Who said so.</param>
    public async Task<Result> ConfirmManagedAsync(Guid? actorId, CancellationToken cancellationToken = default)
    {
        // It may be the library without anybody saying so by now: an adopted folder it lay in was forgotten, or
        // nothing was imported yet.
        await EnsureManagedAsync(cancellationToken);
        while (true)
        {
            if (await library.FindProblemAsync(cancellationToken) is not { } problem)
            {
                // The disk came back while they were reading, and nothing has to change.
                return Result.Success();
            }

            if (problem.Code != ImportReasons.LibraryNotRecognised)
            {
                return Result.Failure(new Error(problem.Code!, problem.Reason));
            }

            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            Guid mark;
            try
            {
                mark = library.Claim();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Result.Failure(LibraryFolderErrors.LibraryNotWritable);
            }

            LibraryRoot? managed = null;
            var isRecorded = await TryChangeAsync(
                folders,
                async token =>
                {
                    var now = clock.GetUtcNow();
                    managed = await dbContext.LibraryRoots.FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, token);
                    if (managed is null)
                    {
                        managed = LibraryRoot.Create(LibraryRootKind.Managed, ManagedName, library.ConfiguredPath, autoAdopt: false, now);
                        dbContext.LibraryRoots.Add(managed);
                    }

                    managed.FollowConfiguration(library.ConfiguredPath, now);
                    managed.Recognise(mark, now);
                    await audit.RecordAsync(
                        new AdminAuditEntry(actorId, "library.confirmed", "library_root", managed.Id.ToString(), managed.Name), token);
                },
                cancellationToken);
            if (!isRecorded)
            {
                continue;
            }

            await library.FindProblemAsync(cancellationToken);
            if (managed is { Enabled: true })
            {
                await scans.RequestAsync(managed.Id, LibraryScanTrigger.Scheduled, requestedBy: null, cancellationToken);
            }

            return Result.Success();
        }
    }

    public async Task<Result<LibraryRoot>> AddAsync(
        string? name, string? path, bool autoAdopt, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var folders = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
            var check = rules.Check(path, folders);
            if (check.IsFailure)
            {
                return Result<LibraryRoot>.Failure(check.Error);
            }

            var root = LibraryRoot.Create(
                LibraryRootKind.Adopted,
                string.IsNullOrWhiteSpace(name) ? NameOf(check.Value) : name,
                check.Value,
                autoAdopt,
                clock.GetUtcNow());
            if (await TryChangeAsync(folders, _ => Task.FromResult(dbContext.LibraryRoots.Add(root)), cancellationToken))
            {
                return Result<LibraryRoot>.Success(root);
            }
        }
    }

    /// <summary>
    /// Changes the set of folders, one caller at a time. Comparing folders follows links on disks that may be
    /// slow, so it is done before and not in the transaction; this makes sure that the folders are still the
    /// ones that were <paramref name="judged"/>. False when they are not, and then nothing was changed.
    /// </summary>
    private async Task<bool> TryChangeAsync(
        List<LibraryRoot> judged, Func<CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        var isCurrent = false;
        await unitOfWork.ExecuteAsync(
            async token =>
            {
                await dbContext.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({FoldersLock}, 0))", token);
                var folders = await dbContext.LibraryRoots.AsNoTracking().Select(root => new { root.Id, root.Path }).ToListAsync(token);
                isCurrent = folders.Count == judged.Count
                    && folders.TrueForAll(folder => judged.Exists(root => root.Id == folder.Id && root.Path == folder.Path));
                if (isCurrent)
                {
                    await change(token);
                    await dbContext.SaveChangesAsync(token);
                }
            },
            cancellationToken);
        return isCurrent;
    }

    public async Task<Result> UpdateAsync(
        Guid id, string? name, bool? enabled, bool? autoAdopt, CancellationToken cancellationToken = default)
    {
        var result = Result.Success();
        await unitOfWork.ExecuteAsync(
            async token =>
            {
                var root = await dbContext.LibraryRoots.FirstOrDefaultAsync(candidate => candidate.Id == id, token);
                if (root is null || root.RemovalRequestedAt is not null)
                {
                    result = Result.Failure(root is null ? LibraryFolderErrors.RootNotFound : LibraryFolderErrors.RootBeingRemoved);
                    return;
                }

                root.Update(name, enabled, autoAdopt, clock.GetUtcNow());
                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);
        return result;
    }

    /// <summary>
    /// Forgets an adopted folder: its files leave the library and stay on the disk. Only asked for here;
    /// the worker does it in batches, because a folder can hold thousands of files.
    /// </summary>
    public async Task<Result> RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var result = Result.Success();
        await unitOfWork.ExecuteAsync(
            async token =>
            {
                var root = await dbContext.LibraryRoots.FirstOrDefaultAsync(candidate => candidate.Id == id, token);
                if (root is null || root.Kind == LibraryRootKind.Managed)
                {
                    result = Result.Failure(root is null ? LibraryFolderErrors.RootNotFound : LibraryFolderErrors.ManagedRoot);
                    return;
                }

                root.RequestRemoval(clock.GetUtcNow());
                await dbContext.SaveChangesAsync(token);

                // Whatever scan has it stops at its next batch; nothing is removed under a running one.
                await dbContext.LibraryScans
                    .Where(scan => scan.RootId == id && (scan.State == LibraryScanState.Queued || scan.State == LibraryScanState.Running))
                    .ExecuteUpdateAsync(set => set.SetProperty(scan => scan.CancelRequested, true), token);
            },
            cancellationToken);
        return result;
    }

    /// <summary>
    /// The folders mounted where a packaged installation puts them. Only their names and only the first
    /// level: this helps to type a path, and is not a way to look around the server's disk.
    /// </summary>
    public async Task<IReadOnlyList<LibraryFolderSuggestion>> SuggestAsync(CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        return
        [
            .. reader.ListFolders(options.AdoptionBase, MaxSuggestions).Select(name =>
            {
                var path = Path.Combine(options.AdoptionBase, name);
                var added = existing.Any(root => root.Path == path);
                var check = added ? Result<string>.Success(path) : rules.Check(path, existing);
                return new LibraryFolderSuggestion(name, path, added, check.IsFailure ? check.Error : null);
            }),
        ];
    }

    private static string NameOf(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;
}
