using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Metadata.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Accepted">How many files the action was applied to.</param>
/// <param name="Skipped">The others, each with the reason it was not.</param>
public sealed record LibraryActionResult(int Accepted, IReadOnlyList<LibrarySkippedFile> Skipped);

public sealed record LibrarySkippedFile(Guid FileId, string Code, string Message);

/// <summary>What an administrator says a file is.</summary>
/// <param name="WorkId">A title of the catalogue; the rest of the identity is then taken from it.</param>
/// <param name="Title">Used when nobody can check the id: no provider is configured, or a film has no id at all.</param>
/// <param name="Season">Together with <paramref name="Episodes"/>: which episodes the file holds. Null leaves what its name says.</param>
public sealed record LibraryAssignment(
    LibraryFileKind Kind,
    Guid? WorkId = null,
    string? Provider = null,
    string? ExternalId = null,
    string? Title = null,
    int? Year = null,
    int? Season = null,
    IReadOnlyList<int>? Episodes = null);

/// <summary>
/// What an administrator decides about files. Every action only changes what is on record and answers at
/// once; the workers do the rest. Nothing here touches the disk.
/// </summary>
public sealed class LibraryFileActions(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryFileEvents events,
    LibraryIdentification identification,
    ICatalogQuery catalog,
    IMetadataIdentification metadata,
    LibraryWorkSignal signal,
    TimeProvider clock)
{
    /// <summary>Most files one request may name. Adopting everything a scan matched names none.</summary>
    public const int MaxFilesPerRequest = 1000;

    public const int MaxEpisodesPerFile = 50;

    private const int BatchSize = 200;

    private static readonly LibrarySkippedFile[] NothingSkipped = [];

    /// <summary>Accepts every confident proposal of a folder.</summary>
    public async Task<Result<LibraryActionResult>> AdoptMatchedAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        var root = await dbContext.LibraryRoots.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == rootId, cancellationToken);
        if (root is null || root.RemovalRequestedAt is not null)
        {
            return Result<LibraryActionResult>.Failure(root is null ? LibraryFolderErrors.RootNotFound : LibraryFolderErrors.RootBeingRemoved);
        }

        var ids = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.RootId == rootId && file.State == LibraryFileState.Matched)
            .OrderBy(file => file.Id)
            .Select(file => file.Id)
            .ToListAsync(cancellationToken);
        return await AcceptAsync(ids, cancellationToken);
    }

    /// <summary>
    /// Accepts the files named. One whose proposal is doubtful is accepted only where choosing it is an
    /// answer in itself: a film nobody could look up, whose name is all there is to go by.
    /// </summary>
    public async Task<Result<LibraryActionResult>> AdoptAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken = default) =>
        CheckCount(fileIds) is { } error
            ? Result<LibraryActionResult>.Failure(error)
            : await AcceptAsync([.. fileIds.Distinct()], cancellationToken);

    private async Task<Result<LibraryActionResult>> AcceptAsync(List<Guid> ids, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var result = await ChangeAsync(
            ids,
            (_, file, _) =>
            {
                switch (file.State)
                {
                    case LibraryFileState.Matched:
                        file.Accept(takesOver: false, now);
                        return Task.FromResult<Error?>(null);
                    case LibraryFileState.NeedsReview when IsNameEnough(file):
                        file.Assign(
                            new LibraryTarget(LibraryFileKind.Movie, file.MatchTitle!, file.MatchYear, file.MatchProvider, file.MatchExternalId, file.WorkId),
                            season: null,
                            episodes: []);
                        file.Accept(takesOver: false, now);
                        return Task.FromResult<Error?>(null);
                    case LibraryFileState.NeedsReview:
                        return Task.FromResult<Error?>(LibraryFolderErrors.NeedsAnswer);
                    default:
                        return Task.FromResult<Error?>(LibraryFolderErrors.NotAdoptable(file.State));
                }
            },
            cancellationToken);
        signal.AdoptionRequested();
        return result;
    }

    /// <summary>
    /// A film whose own name is the only thing that says what it is. A person choosing it confirms the
    /// name, unless something else was found that contradicts it: then they have to say which one it is.
    /// </summary>
    private static bool IsNameEnough(LibraryFile file) =>
        file is { Kind: LibraryFileKind.Movie, MatchSource: LibraryMatchSource.FileName, MatchTitle: not null }
        && file.Reason is LibraryReasons.NoProvider or LibraryReasons.NoCandidate;

    /// <summary>
    /// Records what an administrator says some files are. No scan changes it after that. The files are
    /// then proposals like any other, except one that is in the library already: that one is corrected.
    /// </summary>
    /// <param name="adopt">Whether to add them to the library in the same step.</param>
    public async Task<Result<LibraryActionResult>> AssignAsync(
        IReadOnlyCollection<Guid> fileIds, LibraryAssignment assignment, bool adopt = false, CancellationToken cancellationToken = default)
    {
        if (CheckCount(fileIds) is { } countError)
        {
            return Result<LibraryActionResult>.Failure(countError);
        }

        if (CheckEpisodes(fileIds, assignment) is { } episodesError)
        {
            return Result<LibraryActionResult>.Failure(episodesError);
        }

        if (CheckTitle(assignment) is { } titleError)
        {
            return Result<LibraryActionResult>.Failure(titleError);
        }

        var resolved = await ResolveAsync(assignment, cancellationToken);
        if (resolved.IsFailure)
        {
            return Result<LibraryActionResult>.Failure(resolved.Error);
        }

        var (target, work) = resolved.Value;

        var now = clock.GetUtcNow();
        var result = await ChangeAsync(
            [.. fileIds.Distinct()],
            async (root, file, token) =>
            {
                // Bringing back one that was left out is a decision of its own; one that is not there, or
                // cannot be read, has nothing to be played.
                if (file.State is LibraryFileState.Missing or LibraryFileState.Failed or LibraryFileState.Ignored)
                {
                    return LibraryFolderErrors.NotAdoptable(file.State);
                }

                var season = assignment.Season ?? file.SeasonNumber;
                var episodes = assignment.Episodes ?? file.EpisodeNumbers;
                if (target.Kind == LibraryFileKind.Series && (season is null || episodes.Count == 0))
                {
                    return LibraryFolderErrors.EpisodesRequired;
                }

                if (file.State == LibraryFileState.Registered && IsWhatItIs(file, target, season, episodes))
                {
                    file.Confirm();
                    return null;
                }

                var isUnderWay = file.State is LibraryFileState.Registered or LibraryFileState.Adopting;
                if (file.State == LibraryFileState.Registered)
                {
                    await events.ForgottenAsync(root, file, token);
                }

                file.Assign(target, season, episodes);
                if (isUnderWay || adopt)
                {
                    file.Accept(takesOver: false, now);
                }
                else
                {
                    await identification.SettleAsync(file, _ => work, token);
                    await dbContext.SaveChangesAsync(token);
                }

                return null;
            },
            cancellationToken);
        signal.AdoptionRequested();
        if (result.IsSuccess && result.Value.Accepted > 0)
        {
            await AskAboutTheRestAsync([.. fileIds.Distinct()], cancellationToken);
        }

        return result;
    }

    /// <summary>Whether a file in the library is in it as exactly this title and these episodes.</summary>
    private static bool IsWhatItIs(LibraryFile file, LibraryTarget target, int? season, IReadOnlyCollection<int> episodes) =>
        file.Kind == target.Kind
        && (target.WorkId is { } workId
            ? file.WorkId == workId
            : target.ExternalId is not null && file.MatchExternalId == target.ExternalId && file.MatchProvider == target.Provider)
        && (file.Kind == LibraryFileKind.Movie
            || (file.SeasonNumber == season && file.EpisodeNumbers.ToHashSet().SetEquals(episodes)));

    /// <summary>
    /// What an administrator says one file is answers for the other files of the folder with the same title
    /// in their names. Those still waiting because of that title are identified again: they become a
    /// proposal, never part of the library by themselves.
    /// </summary>
    private async Task AskAboutTheRestAsync(IReadOnlyCollection<Guid> assigned, CancellationToken cancellationToken)
    {
        var titles = dbContext.LibraryFiles.AsNoTracking()
            .Where(file => assigned.Contains(file.Id) && file.MatchLocked && file.TitleKey != null);
        var waiting = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.State == LibraryFileState.NeedsReview && !file.MatchLocked)
            .Where(file => LibraryReasons.AboutTheTitle.Contains(file.Reason))
            .Where(file => titles.Any(title =>
                title.RootId == file.RootId
                && title.Kind == file.Kind
                && title.TitleKey == file.TitleKey
                && title.ParsedYear == file.ParsedYear))
            .Select(file => file.Id)
            .ToListAsync(cancellationToken);
        if (waiting.Count > 0)
        {
            await AskForMatchAsync(waiting, unlock: false, [LibraryFileState.NeedsReview], cancellationToken);
        }
    }

    /// <summary>Leaves files out. One that was in the library leaves it, and stays on the disk.</summary>
    public async Task<Result<LibraryActionResult>> IgnoreAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken = default) =>
        CheckCount(fileIds) is { } error
            ? Result<LibraryActionResult>.Failure(error)
            : await ChangeAsync(
                [.. fileIds.Distinct()],
                async (root, file, token) =>
                {
                    if (file.State == LibraryFileState.Registered
                        || file is { State: LibraryFileState.Missing, ReturnsTo: LibraryFileState.Registered })
                    {
                        await events.ForgottenAsync(root, file, token);
                    }

                    if (file.State == LibraryFileState.Missing)
                    {
                        // There is no file to leave out; what goes is the record of one that was.
                        dbContext.LibraryFiles.Remove(file);
                    }
                    else if (file.State != LibraryFileState.Ignored)
                    {
                        file.MarkIgnored(LibraryReasons.LeftOut, "Left out by an administrator.");
                    }

                    return null;
                },
                cancellationToken);

    /// <summary>Takes files that were left out back into account.</summary>
    public async Task<Result<LibraryActionResult>> RestoreAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken = default) =>
        CheckCount(fileIds) is { } error
            ? Result<LibraryActionResult>.Failure(error)
            : await AskForMatchAsync(fileIds, unlock: false, [LibraryFileState.Ignored], cancellationToken);

    /// <summary>
    /// Identifies files again from their names. An administrator's own earlier choice for them is
    /// forgotten: asking again is how one takes it back.
    /// </summary>
    public async Task<Result<LibraryActionResult>> MatchAgainAsync(IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken = default) =>
        CheckCount(fileIds) is { } error
            ? Result<LibraryActionResult>.Failure(error)
            : await AskForMatchAsync(
                fileIds,
                unlock: true,
                [LibraryFileState.Matched, LibraryFileState.NeedsReview, LibraryFileState.Duplicate, LibraryFileState.Failed],
                cancellationToken);

    private async Task<Result<LibraryActionResult>> AskForMatchAsync(
        IReadOnlyCollection<Guid> fileIds, bool unlock, LibraryFileState[] from, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(
            [.. fileIds.Distinct()],
            (_, file, _) =>
            {
                if (!from.Contains(file.State))
                {
                    return Task.FromResult<Error?>(unlock ? LibraryFolderErrors.NotMatchable(file.State) : LibraryFolderErrors.NotLeftOut);
                }

                if (unlock)
                {
                    file.Unlock();
                }

                file.MarkNeedsReview(LibraryReasons.MatchRequested, "It is being identified again.");
                return Task.FromResult<Error?>(null);
            },
            cancellationToken);
        signal.ScanRequested();
        return result;
    }

    /// <summary>Plays this copy instead of the one the library plays now. The other one stays on the disk.</summary>
    public async Task<Result<LibraryActionResult>> UseCopyAsync(Guid fileId, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        Error? refusal = null;
        var result = await ChangeAsync(
            [fileId],
            (_, file, _) =>
            {
                refusal = file.State == LibraryFileState.Duplicate
                    || file is { State: LibraryFileState.NeedsReview, Reason: LibraryReasons.EpisodesOverlap }
                        ? null
                        : LibraryFolderErrors.NotACopy;
                if (refusal is null)
                {
                    file.Accept(takesOver: true, now);
                }

                return Task.FromResult(refusal);
            },
            cancellationToken);
        if (result.IsSuccess && result.Value.Skipped is [{ } skipped])
        {
            // There was only one file, so its reason is the answer.
            return Result<LibraryActionResult>.Failure(new Error(skipped.Code, skipped.Message));
        }

        signal.AdoptionRequested();
        return result;
    }

    // -- resolving a title ------------------------------------------------------------------------

    /// <param name="Work">The title as the catalogue has it, when it does.</param>
    private sealed record Resolved(LibraryTarget Target, WorkSummary? Work = null);

    private async Task<Result<Resolved>> ResolveAsync(LibraryAssignment assignment, CancellationToken cancellationToken)
    {
        if (assignment.WorkId is { } workId)
        {
            return await catalog.GetByIdAsync(new WorkId(workId), cancellationToken) is { } work
                ? Found(LibraryMatchSession.TargetOf(work), work)
                : Result<Resolved>.Failure(LibraryFolderErrors.UnknownTitle);
        }

        var title = string.IsNullOrWhiteSpace(assignment.Title) ? null : assignment.Title.Trim();
        var provider = assignment.Provider?.Trim().ToLowerInvariant();
        var externalId = assignment.ExternalId?.Trim();
        if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(externalId))
        {
            // Only a film can be just a title: without a provider nobody knows the episodes of a series.
            return title is not null && assignment.Kind == LibraryFileKind.Movie
                ? Found(new LibraryTarget(LibraryFileKind.Movie, title, assignment.Year))
                : Result<Resolved>.Failure(LibraryFolderErrors.TitleRequired);
        }

        if (!Enum.TryParse<MetadataProvider>(provider, ignoreCase: true, out var known) || !Enum.IsDefined(known)
            || externalId.Length > LibraryFile.ExternalIdMaxLength)
        {
            return Result<Resolved>.Failure(LibraryFolderErrors.UnknownTitle);
        }

        if (await catalog.FindByExternalIdAsync(
                known, externalId, LibraryMatchSession.WorkKindOf(assignment.Kind), cancellationToken) is { } owned)
        {
            return Found(LibraryMatchSession.TargetOf(owned), owned);
        }

        var answer = await metadata.FindByIdAsync(provider, externalId, LibraryMatchSession.MediaKindOf(assignment.Kind), cancellationToken);
        if (answer.Candidates is [var found, ..])
        {
            return Found(new LibraryTarget(assignment.Kind, found.Title, found.Year, found.Provider, found.ExternalId));
        }

        return answer.Status switch
        {
            MetadataAnswerStatus.Answered => Result<Resolved>.Failure(LibraryFolderErrors.UnknownTitle),
            // The person has already chosen; that nobody can confirm it right now is no reason to refuse.
            _ when title is not null => Found(new LibraryTarget(assignment.Kind, title, assignment.Year, provider, externalId)),
            _ => Result<Resolved>.Failure(LibraryFolderErrors.ProviderUnavailable),
        };
    }

    private static Result<Resolved> Found(LibraryTarget target, WorkSummary? work = null) =>
        Result<Resolved>.Success(new Resolved(target, work));

    private static Error? CheckCount(IReadOnlyCollection<Guid> fileIds) => fileIds.Count switch
    {
        0 => LibraryFolderErrors.FilesRequired,
        > MaxFilesPerRequest => LibraryFolderErrors.TooManyFiles,
        _ => null,
    };

    /// <summary>The first year of film and the last a title can be announced for: what the person typed becomes a work.</summary>
    private const int FirstYear = 1870;

    private const int YearsAhead = 5;

    private Error? CheckTitle(LibraryAssignment assignment)
    {
        if (assignment.Year is { } year && (year < FirstYear || year > clock.GetUtcNow().Year + YearsAhead))
        {
            return LibraryFolderErrors.YearInvalid;
        }

        return assignment.Title?.Trim().Length > LibraryFile.TitleMaxLength ? LibraryFolderErrors.TitleTooLong : null;
    }

    private static Error? CheckEpisodes(IReadOnlyCollection<Guid> fileIds, LibraryAssignment assignment)
    {
        if (assignment.Season is null && assignment.Episodes is null)
        {
            return null;
        }

        if (fileIds.Distinct().Count() > 1)
        {
            return LibraryFolderErrors.EpisodesForOneFile;
        }

        return assignment.Season is not null and (< 0 or > 9999)
            || assignment.Episodes is not { Count: > 0 and <= MaxEpisodesPerFile } episodes
            || episodes.Any(number => number is < 0 or > 99_999)
            || episodes.Distinct().Count() != episodes.Count
                ? LibraryFolderErrors.EpisodesInvalid
                : null;
    }

    // -- applying ---------------------------------------------------------------------------------

    /// <summary>
    /// Applies a change to files in batches, each in a unit of work of its own, and starts a batch again
    /// when a worker got to one of its files first.
    /// </summary>
    /// <param name="change">Returns why a file was left as it was, or null when it was changed.</param>
    private async Task<Result<LibraryActionResult>> ChangeAsync(
        List<Guid> ids, Func<LibraryRoot, LibraryFile, CancellationToken, Task<Error?>> change, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return Result<LibraryActionResult>.Success(new LibraryActionResult(0, NothingSkipped));
        }

        var roots = await dbContext.LibraryRoots.AsNoTracking().ToDictionaryAsync(root => root.Id, cancellationToken);
        var accepted = 0;
        var skipped = new List<LibrarySkippedFile>();
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            for (var tries = 1; ; tries++)
            {
                dbContext.ChangeTracker.Clear();
                var changed = 0;
                var left = new List<LibrarySkippedFile>();
                try
                {
                    await unitOfWork.ExecuteAsync(
                        async token =>
                        {
                            var files = await dbContext.LibraryFiles.Where(file => chunk.Contains(file.Id)).ToListAsync(token);
                            left.AddRange(chunk.Except(files.Select(file => file.Id)).Select(id => Skip(id, LibraryFolderErrors.FileNotFound)));
                            foreach (var file in files)
                            {
                                var root = roots[file.RootId];
                                var error = root.RemovalRequestedAt is not null
                                    ? LibraryFolderErrors.RootBeingRemoved
                                    : await change(root, file, token);
                                if (error is { } reason)
                                {
                                    left.Add(Skip(file.Id, reason));
                                }
                                else
                                {
                                    changed++;
                                }
                            }

                            await dbContext.SaveChangesAsync(token);
                        },
                        cancellationToken);
                    accepted += changed;
                    skipped.AddRange(left);
                    break;
                }
                catch (Exception exception) when (LibraryConflicts.IsConflict(exception))
                {
                    if (tries < LibraryConflicts.MaxTries)
                    {
                        continue;
                    }

                    if (ids.Count == 1)
                    {
                        return Result<LibraryActionResult>.Failure(LibraryFolderErrors.FileBusy);
                    }

                    skipped.AddRange(chunk.Select(id => Skip(id, LibraryFolderErrors.FileBusy)));
                    break;
                }
            }
        }

        dbContext.ChangeTracker.Clear();
        return Result<LibraryActionResult>.Success(new LibraryActionResult(accepted, skipped));
    }

    private static LibrarySkippedFile Skip(Guid id, Error reason) => new(id, reason.Code, reason.Message);
}
