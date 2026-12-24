using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Metadata.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Decides which title each file of a library folder is. The order is fixed: an id somebody wrote on the
/// file, what an administrator already said about the same title in the same folder, the catalogue, and
/// only then a provider.
/// <para>
/// An identification is confident only for an id that a provider or the catalogue knows, or for the exact
/// title and year. Nothing is accepted for being similar: everything else is left for a person, with
/// what was found and the reason it was not enough.
/// </para>
/// </summary>
public sealed class LibraryMatcher(
    ImportDbContext dbContext,
    ICatalogQuery catalogQuery,
    IMetadataIdentification metadata,
    ILogger<LibraryMatcher> logger)
{
    /// <summary>
    /// Opens the memory of one scan: the catalogue as it is now, and every question already asked, so
    /// that three hundred episodes of a series are one search.
    /// </summary>
    public async Task<LibraryMatchSession> OpenAsync(Guid rootId, CancellationToken cancellationToken = default)
    {
        var works = await catalogQuery.ListAsync(cancellationToken);
        var chosen = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.RootId == rootId && file.MatchLocked && file.TitleKey != null && file.MatchTitle != null)
            .Select(file => new
            {
                file.Kind,
                Key = file.TitleKey!,
                Year = file.ParsedYear,
                Target = new LibraryTarget(
                    file.Kind, file.MatchTitle!, file.MatchYear, file.MatchProvider, file.MatchExternalId, file.WorkId),
            })
            .ToListAsync(cancellationToken);

        // Two files of one title that an administrator gave different answers say nothing about a third.
        var choices = chosen
            .GroupBy(choice => (choice.Kind, choice.Key, choice.Year))
            .Where(group => group.Select(choice => (choice.Target.Provider, choice.Target.ExternalId, choice.Target.Title)).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Target);

        return new LibraryMatchSession(works, choices, metadata, logger);
    }
}

/// <summary>The identifications of one scan. Not shared between scans and not safe for concurrent use.</summary>
public sealed class LibraryMatchSession
{
    public const int MaxCandidates = 5;

    private const int MaxOverviewLength = 300;

    private const int MaxPosterUrlLength = 500;

    /// <summary>
    /// Failed questions in a row after which the providers are left alone for the rest of the scan: every
    /// title would wait for the same timeout to learn the same thing.
    /// </summary>
    private const int MaxFailuresInARow = 3;

    private readonly IMetadataIdentification metadata;
    private readonly ILogger logger;
    private readonly IReadOnlyDictionary<(LibraryFileKind Kind, string Key, int? Year), LibraryTarget> choices;
    private readonly Dictionary<Guid, WorkSummary> worksById;
    private readonly ILookup<(WorkKind Kind, string Key), WorkSummary> worksByTitle;
    private readonly ILookup<(WorkKind Kind, string Provider, string Value), WorkSummary> worksByExternalId;
    private readonly Dictionary<(LibraryFileKind, string, int?), LibraryMatch> byTitle = [];
    private readonly Dictionary<(LibraryFileKind, LibraryExternalId), IdAnswer> byId = [];
    private int failuresInARow;

    internal LibraryMatchSession(
        IReadOnlyList<WorkSummary> works,
        IReadOnlyDictionary<(LibraryFileKind Kind, string Key, int? Year), LibraryTarget> choices,
        IMetadataIdentification metadata,
        ILogger logger)
    {
        this.metadata = metadata;
        this.logger = logger;
        this.choices = choices;
        worksById = works.ToDictionary(work => work.Id.Value);
        worksByTitle = works
            .Select(work => (Work: work, Key: LibraryTitles.KeyOf(work.Title)))
            .Where(entry => entry.Key is not null)
            .ToLookup(entry => (entry.Work.Kind, entry.Key!), entry => entry.Work);
        worksByExternalId = works
            .SelectMany(work => work.ExternalIds.Select(id => (Work: work, Id: id)))
            .ToLookup(entry => (entry.Work.Kind, ProviderName(entry.Id.Provider), entry.Id.Value), entry => entry.Work);
    }

    /// <summary>How many times a provider was asked something.</summary>
    public int Questions { get; private set; }

    /// <summary>The ids already read from .nfo files, so that a series' own is opened once for all its episodes.</summary>
    internal Dictionary<string, IReadOnlyList<LibraryExternalId>> NfoIds { get; } = new(StringComparer.Ordinal);

    public WorkSummary? FindWork(Guid workId) => worksById.GetValueOrDefault(workId);

    /// <param name="nfoIds">
    /// Reads the ids of the .nfo beside the file. Only called when the name itself carries none.
    /// </param>
    public async Task<LibraryMatch> MatchAsync(
        LibraryNameReading name,
        Func<Task<IReadOnlyList<LibraryExternalId>>> nfoIds,
        CancellationToken cancellationToken = default)
    {
        var ids = name.Ids;
        var idSource = LibraryMatchSource.NameId;
        if (ids.Count == 0 && !name.NamesDisagree)
        {
            ids = await nfoIds();
            idSource = LibraryMatchSource.NfoId;
        }

        LibraryMatch match;
        if (name.NamesDisagree)
        {
            // Asked all the same, so that the person who decides has something to choose from.
            var byName = await MatchTitleAsync(name, cancellationToken);
            match = Review(LibraryReasons.NamesDisagree, "The file and its folder name two different titles or years.", FoundBy(byName));
        }
        else if (ids.Count > 0 && await MatchIdsAsync(name, ids, idSource, cancellationToken) is { } byId)
        {
            match = byId;
        }
        else
        {
            match = await MatchTitleAsync(name, cancellationToken);
        }

        return name.IsPart && match.IsConfident
            ? Review(LibraryReasons.SplitFile, "It looks like one part of a film split over several files.", [CandidateOf(match.Target!)])
            : match;
    }

    // -- by id ------------------------------------------------------------------------------------

    private enum IdStatus
    {
        Known,
        Unknown,
        Unavailable,
        NobodyToAsk,
    }

    private sealed record IdAnswer(IdStatus Status, LibraryTarget? Target = null, string? ImdbId = null, string? TvdbId = null, string? TmdbId = null);

    /// <summary>Null when the ids could not be checked by anybody and the title has to do.</summary>
    private async Task<LibraryMatch?> MatchIdsAsync(
        LibraryNameReading name,
        IReadOnlyList<LibraryExternalId> ids,
        LibraryMatchSource source,
        CancellationToken cancellationToken)
    {
        if (ids.Distinct().GroupBy(id => id.Provider).Any(group => group.Count() > 1))
        {
            return Review(LibraryReasons.ConflictingIds, "The names give two different ids of the same provider.", []);
        }

        var unavailable = false;
        var nobody = false;
        foreach (var id in ids.Distinct())
        {
            var answer = await AskForIdAsync(name.Kind, id, cancellationToken);
            if (answer is { Status: IdStatus.Known, Target: { } target })
            {
                var contradicts = ids.Any(other =>
                    (other.Provider == "imdb" && answer.ImdbId is not null && answer.ImdbId != other.Value)
                    || (other.Provider == "tvdb" && answer.TvdbId is not null && answer.TvdbId != other.Value)
                    || (other.Provider == "tmdb" && answer.TmdbId is not null && answer.TmdbId != other.Value));
                return contradicts
                    ? Review(LibraryReasons.ConflictingIds, "The ids in the names belong to different titles.", [CandidateOf(target)])
                    : new LibraryMatch(source, LibraryMatchConfidence.High, target, []);
            }

            unavailable |= answer.Status == IdStatus.Unavailable;
            nobody |= answer.Status == IdStatus.NobodyToAsk;
        }

        if (unavailable)
        {
            return Unavailable([]);
        }

        if (nobody)
        {
            return null;
        }

        return Review(
            LibraryReasons.UnknownId,
            $"No provider knows {string.Join(", ", ids.Distinct().Select(id => $"{id.Provider} {id.Value}"))}.",
            FoundBy(await MatchTitleAsync(name, cancellationToken)));
    }

    private async Task<IdAnswer> AskForIdAsync(LibraryFileKind kind, LibraryExternalId id, CancellationToken cancellationToken)
    {
        if (worksByExternalId[(WorkKindOf(kind), id.Provider, id.Value)].FirstOrDefault() is { } work)
        {
            return new IdAnswer(IdStatus.Known, TargetOf(work));
        }

        if (byId.TryGetValue((kind, id), out var known))
        {
            return known;
        }

        var answer = await AskAsync(token => metadata.FindByIdAsync(id.Provider, id.Value, MediaKindOf(kind), token), cancellationToken);
        var result = answer switch
        {
            { Candidates: [var candidate, ..] } => new IdAnswer(
                IdStatus.Known, TargetOf(kind, candidate), candidate.ImdbId, candidate.TvdbId, candidate.TmdbId),
            { Status: MetadataAnswerStatus.Unavailable } => new IdAnswer(IdStatus.Unavailable),
            { Status: MetadataAnswerStatus.NoProvider } => new IdAnswer(IdStatus.NobodyToAsk),
            _ => new IdAnswer(IdStatus.Unknown),
        };
        byId[(kind, id)] = result;
        return result;
    }

    // -- by title ---------------------------------------------------------------------------------

    private async Task<LibraryMatch> MatchTitleAsync(LibraryNameReading name, CancellationToken cancellationToken)
    {
        if (name.Title is null || name.TitleKey is null)
        {
            return Review(LibraryReasons.NoTitle, "The name holds no title.", []);
        }

        var question = (name.Kind, name.TitleKey, name.Year);
        if (choices.TryGetValue(question, out var chosen))
        {
            return new LibraryMatch(LibraryMatchSource.Administrator, LibraryMatchConfidence.High, chosen, []);
        }

        if (!byTitle.TryGetValue(question, out var match))
        {
            match = await SearchAsync(name.Kind, name.Title, name.TitleKey, name.Year, cancellationToken);
            byTitle[question] = match;
        }

        return match;
    }

    private async Task<LibraryMatch> SearchAsync(
        LibraryFileKind kind, string title, string key, int? year, CancellationToken cancellationToken)
    {
        var sameTitle = worksByTitle[(WorkKindOf(kind), key)].ToList();
        var owned = sameTitle.Where(work => work.Year == year && year is not null).ToList();
        if (owned.Count == 1)
        {
            return new LibraryMatch(LibraryMatchSource.Catalog, LibraryMatchConfidence.High, TargetOf(owned[0]), []);
        }

        if (owned.Count > 1)
        {
            return Review(LibraryReasons.SeveralCandidates, "The catalogue has several titles with this name and year.", owned.Select(CandidateOf));
        }

        // A series is asked for by its title alone and its year compared here: providers disagree by a year
        // about when one started, and filtering by it would hide the only candidate.
        var answer = await AskAsync(
            token => metadata.SearchAsync(title, kind == LibraryFileKind.Movie ? year : null, MediaKindOf(kind), token), cancellationToken);
        var exact = answer.Candidates.Where(candidate => IsCalled(candidate, key)).ToList();
        var known = sameTitle.Select(CandidateOf).Concat(answer.Candidates.Select(candidate => CandidateOf(kind, candidate))).ToList();

        if (year is not null)
        {
            var sameYear = exact.Where(candidate => candidate.Year == year).ToList();
            if (sameYear.Count > 0)
            {
                // Two providers answering with the same film are one film. One provider answering twice
                // really has two of them.
                return sameYear.GroupBy(candidate => candidate.Provider).Any(group => group.Count() > 1)
                    ? Review(LibraryReasons.SeveralCandidates, "Several titles have this name and year.", known)
                    : new LibraryMatch(LibraryMatchSource.Provider, LibraryMatchConfidence.High, TargetOf(kind, sameYear[0]), []);
            }
        }
        else if (kind == LibraryFileKind.Series)
        {
            var titles = exact.Select(candidate => (candidate.Year, WorkId: (Guid?)null))
                .Concat(sameTitle.Select(work => (work.Year, WorkId: (Guid?)work.Id.Value)))
                .ToList();
            var single = titles.Select(found => found.Year).Distinct().Count() == 1
                && !exact.GroupBy(candidate => candidate.Provider).Any(group => group.Count() > 1)
                && sameTitle.Count <= 1;

            // Without a year, being the only one is what makes it certain, so everybody has to have answered.
            if (single && answer.Status != MetadataAnswerStatus.Unavailable)
            {
                return sameTitle.Count == 1
                    ? new LibraryMatch(LibraryMatchSource.Catalog, LibraryMatchConfidence.High, TargetOf(sameTitle[0]), [])
                    : new LibraryMatch(LibraryMatchSource.Provider, LibraryMatchConfidence.High, TargetOf(kind, exact[0]), []);
            }

            if (titles.Count > 1 && answer.Status == MetadataAnswerStatus.Answered)
            {
                return Review(LibraryReasons.SeveralCandidates, "Several series have this title and the name gives no year.", known);
            }
        }

        switch (answer.Status)
        {
            case MetadataAnswerStatus.Unavailable:
                return Unavailable(known);
            case MetadataAnswerStatus.NoProvider when kind == LibraryFileKind.Series:
                return Review(
                    LibraryReasons.NoProvider,
                    "A series needs a metadata provider to know its episodes. TVMaze needs no key.",
                    known);
            case MetadataAnswerStatus.NoProvider:
                // A film is only a title and a year, so the name is enough once somebody agrees with it.
                return new LibraryMatch(
                    LibraryMatchSource.FileName,
                    LibraryMatchConfidence.Low,
                    new LibraryTarget(kind, title, year),
                    Best(known),
                    LibraryReasons.NoProvider,
                    "No metadata provider for films is configured, so only the file name says what it is.");
        }

        return kind == LibraryFileKind.Movie && year is not null && known.Count == 0
            ? await SearchWithoutYearAsync(title, key, year.Value, cancellationToken)
            : Explain(kind, title, year, known, sameTitle.Count > 0 || exact.Count > 0);
    }

    /// <summary>
    /// Nothing that year: the name may have the wrong one, and a second search shows the title as it is.
    /// Never a confident answer, whatever it finds.
    /// </summary>
    private async Task<LibraryMatch> SearchWithoutYearAsync(string title, string key, int year, CancellationToken cancellationToken)
    {
        var answer = await AskAsync(token => metadata.SearchAsync(title, null, MetadataMediaKind.Movie, token), cancellationToken);
        var known = answer.Candidates.Select(candidate => CandidateOf(LibraryFileKind.Movie, candidate)).ToList();
        return answer.Status == MetadataAnswerStatus.Unavailable && known.Count == 0
            ? Unavailable([])
            : Explain(LibraryFileKind.Movie, title, year, known, answer.Candidates.Any(candidate => IsCalled(candidate, key)));
    }

    /// <summary>Why what was found is not enough. The file name stays as the proposal of a film nobody knows.</summary>
    private static LibraryMatch Explain(
        LibraryFileKind kind, string title, int? year, List<LibraryCandidate> known, bool sameTitle)
    {
        var (reason, detail) = (known.Count, sameTitle, year) switch
        {
            (0, _, _) => (LibraryReasons.NoCandidate, "No provider knows a title like this."),
            (_, _, null) when kind == LibraryFileKind.Movie => (LibraryReasons.NoYear, "The name gives no year, and a title alone can be several films."),
            (_, true, _) => (LibraryReasons.YearDiffers, "There is a title with this name from another year."),
            _ => (LibraryReasons.TitleDiffers, "What was found has a different title."),
        };

        return new LibraryMatch(
            kind == LibraryFileKind.Movie ? LibraryMatchSource.FileName : LibraryMatchSource.None,
            LibraryMatchConfidence.Low,
            kind == LibraryFileKind.Movie ? new LibraryTarget(kind, title, year) : null,
            Best(known),
            reason,
            detail);
    }

    // -- helpers ----------------------------------------------------------------------------------

    /// <summary>
    /// Whether a provider's title has exactly this name, in the installation's language or in the one the
    /// title was made in: people name files either way.
    /// </summary>
    private static bool IsCalled(MetadataCandidate candidate, string key) =>
        LibraryTitles.KeyOf(candidate.Title) == key || LibraryTitles.KeyOf(candidate.OriginalTitle) == key;

    private async Task<MetadataAnswer> AskAsync(
        Func<CancellationToken, Task<MetadataAnswer>> ask, CancellationToken cancellationToken)
    {
        if (failuresInARow >= MaxFailuresInARow)
        {
            return new MetadataAnswer(MetadataAnswerStatus.Unavailable, []);
        }

        Questions++;
        var answer = await ask(cancellationToken);
        if (answer.Status != MetadataAnswerStatus.Unavailable)
        {
            failuresInARow = 0;
        }
        else if (++failuresInARow == MaxFailuresInARow)
        {
            logger.LogWarning(
                "The metadata providers did not answer {Count} times in a row; the rest of this scan does not ask them.",
                failuresInARow);
        }

        return answer;
    }

    private static LibraryMatch Review(string reason, string detail, IEnumerable<LibraryCandidate> candidates) =>
        new(LibraryMatchSource.None, LibraryMatchConfidence.None, null, Best(candidates), reason, detail);

    /// <summary>What a search by title found, for a file whose title alone does not decide it.</summary>
    private static IEnumerable<LibraryCandidate> FoundBy(LibraryMatch match) =>
        match is { IsConfident: true, Target: { } target } ? [CandidateOf(target)] : match.Candidates;

    private static LibraryMatch Unavailable(IEnumerable<LibraryCandidate> candidates) => Review(
        LibraryReasons.ProviderUnavailable,
        "The metadata provider did not answer. The next scan asks again.",
        candidates);

    /// <summary>A few to choose from, each title once.</summary>
    private static IReadOnlyList<LibraryCandidate> Best(IEnumerable<LibraryCandidate> candidates) =>
        [.. candidates.DistinctBy(candidate => (LibraryTitles.KeyOf(candidate.Title), candidate.Year)).Take(MaxCandidates)];

    /// <summary>A provider's title, or the catalogue's own when it already has it.</summary>
    private LibraryTarget TargetOf(LibraryFileKind kind, MetadataCandidate candidate)
    {
        var owned = FindOwned(kind, candidate);
        return new LibraryTarget(kind, candidate.Title, candidate.Year, candidate.Provider, candidate.ExternalId, owned?.Id.Value);
    }

    private LibraryCandidate CandidateOf(LibraryFileKind kind, MetadataCandidate candidate) => new(
        kind,
        Text.Truncate(candidate.Title, LibraryFile.TitleMaxLength)!,
        candidate.Year,
        candidate.Provider,
        candidate.ExternalId,
        FindOwned(kind, candidate)?.Id.Value,
        Text.Truncate(candidate.Overview, MaxOverviewLength),
        candidate.PosterUrl is { Length: <= MaxPosterUrlLength } poster ? poster : null);

    private WorkSummary? FindOwned(LibraryFileKind kind, MetadataCandidate candidate)
    {
        IEnumerable<(string Provider, string? Value)> ids =
        [
            (candidate.Provider.ToLowerInvariant(), candidate.ExternalId),
            ("tvdb", candidate.TvdbId),
            ("imdb", candidate.ImdbId),
            ("tmdb", candidate.TmdbId),
        ];
        return ids
            .Where(id => !string.IsNullOrEmpty(id.Value))
            .Select(id => worksByExternalId[(WorkKindOf(kind), id.Provider, id.Value!)].FirstOrDefault())
            .FirstOrDefault(work => work is not null);
    }

    internal static LibraryTarget TargetOf(WorkSummary work)
    {
        // IMDb numbers titles but is no provider here, so its id is only the one to keep when it is alone.
        var id = work.ExternalIds.OrderBy(known => known.Provider == MetadataProvider.Imdb).FirstOrDefault();
        return new LibraryTarget(
            work.Kind == WorkKind.Series ? LibraryFileKind.Series : LibraryFileKind.Movie,
            work.Title,
            work.Year,
            id is null ? null : ProviderName(id.Provider),
            id?.Value,
            work.Id.Value);
    }

    private static LibraryCandidate CandidateOf(WorkSummary work) => CandidateOf(TargetOf(work)) with { PosterUrl = work.PosterUrl };

    private static LibraryCandidate CandidateOf(LibraryTarget target) =>
        new(target.Kind, target.Title, target.Year, target.Provider, target.ExternalId, target.WorkId);

    internal static string ProviderName(MetadataProvider provider) => provider.ToString().ToLowerInvariant();

    internal static WorkKind WorkKindOf(LibraryFileKind kind) =>
        kind == LibraryFileKind.Series ? WorkKind.Series : WorkKind.Movie;

    internal static MetadataMediaKind MediaKindOf(LibraryFileKind kind) =>
        kind == LibraryFileKind.Series ? MetadataMediaKind.Series : MetadataMediaKind.Movie;
}
