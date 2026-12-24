using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Problem">Why it could not be added right now, or null when it can.</param>
public sealed record LibraryFolderSuggestion(string Name, string Path, bool Added, Error? Problem);

/// <summary>Adds, changes and removes library folders.</summary>
public sealed class LibraryRootService(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryRootRules rules,
    ImportOptions importOptions,
    LibraryFolderOptions options,
    ILibraryFileReader reader,
    TimeProvider clock,
    ILogger<LibraryRootService> logger)
{
    private const string ManagedName = "Cinomni library";

    private const int MaxSuggestions = 100;

    /// <summary>
    /// Makes the configured library one of the folders, or follows it when the configuration moved it.
    /// The paths of its files are relative, so a library mounted somewhere else is still the same one.
    /// </summary>
    public async Task EnsureManagedAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(importOptions.LibraryRoot));
        var now = clock.GetUtcNow();
        try
        {
            await unitOfWork.ExecuteAsync(
                async token =>
                {
                    var managed = await dbContext.LibraryRoots.FirstOrDefaultAsync(root => root.Kind == LibraryRootKind.Managed, token);
                    if (managed is null)
                    {
                        dbContext.LibraryRoots.Add(LibraryRoot.Create(LibraryRootKind.Managed, ManagedName, path, autoAdopt: false, now));
                    }
                    else
                    {
                        managed.FollowConfiguration(path, now);
                    }

                    await dbContext.SaveChangesAsync(token);
                },
                cancellationToken);
        }
        catch (Exception exception) when (LibraryConflicts.IsConflict(exception))
        {
            // Another host added it first, or the configured library is now a folder that was adopted
            // before. The second one cannot be settled here: an adopted folder is never written to.
            logger.LogWarning(
                exception,
                "The configured library {Path} could not be recorded as a library folder. If that folder was adopted before, remove it from the library folders and restart.",
                path);
        }
    }

    public async Task<Result<LibraryRoot>> AddAsync(
        string? name, string? path, bool autoAdopt, CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.LibraryRoots.AsNoTracking().ToListAsync(cancellationToken);
        var check = rules.Check(path, existing);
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
        try
        {
            await unitOfWork.ExecuteAsync(
                async token =>
                {
                    dbContext.LibraryRoots.Add(root);
                    await dbContext.SaveChangesAsync(token);
                },
                cancellationToken);
        }
        catch (Exception exception) when (LibraryConflicts.IsConflict(exception))
        {
            return Result<LibraryRoot>.Failure(LibraryFolderErrors.OverlapsRoot(root.Name));
        }

        return Result<LibraryRoot>.Success(root);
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
