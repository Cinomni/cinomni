using Cinomni.Catalog.Contracts;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Metadata.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Import.Tests;

/// <summary>
/// When an identification may be accepted without a person reading it, and what the person is told when it
/// may not. The providers are scripted; how a whole folder is identified is proved over a database.
/// </summary>
public sealed class LibraryMatchTests
{
    private readonly ScriptedProviders _providers = new();
    private readonly List<WorkSummary> _works = [];

    [Fact]
    public async Task The_exact_title_and_year_of_a_film_are_enough()
    {
        _providers.Knows("tmdb", "1", "The Quiet Harbour", 1998);
        _providers.Knows("tmdb", "2", "The Quiet Harbour", 2015);
        _providers.Knows("tmdb", "3", "The Quiet Harbour 2", 1998);

        var match = await MatchAsync(Film("quiet harbour, the", 1998));

        Assert.True(match.IsConfident);
        Assert.Equal((LibraryMatchSource.Provider, "1"), (match.Source, match.Target!.ExternalId));
    }

    [Theory]
    [InlineData(1999, LibraryReasons.YearDiffers)]
    [InlineData(null, LibraryReasons.NoYear)]
    public async Task A_film_of_another_year_or_of_none_is_a_question(int? year, string reason)
    {
        _providers.Knows("tmdb", "1", "The Quiet Harbour", 1998);

        var match = await MatchAsync(Film("The Quiet Harbour", year));

        Assert.False(match.IsConfident);
        Assert.Equal(reason, match.Reason);
        Assert.Equal("1", Assert.Single(match.Candidates).ExternalId);
    }

    [Fact]
    public async Task Two_films_of_one_title_and_year_are_a_question_but_two_providers_of_one_film_are_not()
    {
        _providers.Knows("tmdb", "1", "Lantern Road", 1994);
        _providers.Knows("other", "a", "Lantern Road", 1994);
        Assert.True((await MatchAsync(Film("Lantern Road", 1994))).IsConfident);

        _providers.Knows("tmdb", "2", "Lantern Road", 1994);
        Assert.Equal(LibraryReasons.SeveralCandidates, (await MatchAsync(Film("Lantern Road", 1994))).Reason);
    }

    [Fact]
    public async Task A_title_in_the_language_it_was_made_in_is_its_title()
    {
        _providers.Knows("tmdb", "1", "Summer Salt", 2003, original: "Sel de l'Été");

        Assert.True((await MatchAsync(Film("sel de lete", 2003))).IsConfident);
    }

    [Fact]
    public async Task Only_the_one_series_of_a_title_needs_no_year()
    {
        _providers.Knows("tvmaze", "1", "Dockside", 1990, MetadataMediaKind.Series);
        Assert.True((await MatchAsync(Series("Dockside", null))).IsConfident);

        _providers.Knows("tvmaze", "2", "Dockside", 2018, MetadataMediaKind.Series);
        var match = await MatchAsync(Series("Dockside", null));
        Assert.Equal((LibraryReasons.SeveralCandidates, 2), (match.Reason, match.Candidates.Count));

        // Its year settles it.
        Assert.Equal("2", (await MatchAsync(Series("Dockside", 2018))).Target?.ExternalId);
    }

    [Fact]
    public async Task An_id_is_believed_only_when_somebody_knows_it_and_nothing_contradicts_it()
    {
        _providers.Knows("tmdb", "1", "Copper Sky", 2011, imdb: "tt0000001");

        var known = await MatchAsync(Film("whatever", null, new LibraryExternalId("tmdb", "1")));
        Assert.Equal((true, LibraryMatchSource.NameId, "Copper Sky"), (known.IsConfident, known.Source, known.Target?.Title));

        Assert.Equal(LibraryReasons.UnknownId, (await MatchAsync(Film("Copper Sky", 2011, new LibraryExternalId("tmdb", "9")))).Reason);
        Assert.Equal(
            LibraryReasons.ConflictingIds,
            (await MatchAsync(Film("Copper Sky", 2011, new LibraryExternalId("tmdb", "1"), new LibraryExternalId("imdb", "tt0000002")))).Reason);
        Assert.Equal(
            LibraryReasons.ConflictingIds,
            (await MatchAsync(Film("Copper Sky", 2011, new LibraryExternalId("tmdb", "1"), new LibraryExternalId("tmdb", "2")))).Reason);
    }

    [Fact]
    public async Task What_the_library_has_already_is_recognised_without_asking_anybody()
    {
        var work = new WorkSummary(
            WorkId.New(), WorkKind.Movie, "Copper Sky", 2011, WorkStatus.Released, HasAsset: false, [new ExternalId(MetadataProvider.Tmdb, "1")]);
        _works.Add(work);

        var byTitle = await MatchAsync(Film("copper sky", 2011));
        var byId = await MatchAsync(Film("whatever", null, new LibraryExternalId("tmdb", "1")));

        Assert.All([byTitle, byId], match => Assert.Equal((true, work.Id.Value), (match.IsConfident, match.Target!.WorkId!.Value)));
        Assert.Equal(0, _providers.Questions);
    }

    [Fact]
    public async Task Names_that_contradict_each_other_and_pieces_of_a_film_are_never_accepted()
    {
        _providers.Knows("tmdb", "1", "Copper Sky", 2011);

        var disagree = await MatchAsync(Film("Copper Sky", 2011) with { NamesDisagree = true });
        Assert.Equal((LibraryReasons.NamesDisagree, 1), (disagree.Reason, disagree.Candidates.Count));
        Assert.Equal(LibraryReasons.SplitFile, (await MatchAsync(Film("Copper Sky", 2011) with { IsPart = true })).Reason);
    }

    [Fact]
    public async Task Silence_is_not_an_answer_and_is_not_waited_for_a_thousand_times()
    {
        _providers.Status = MetadataAnswerStatus.Unavailable;
        var session = Session();

        for (var film = 0; film < 50; film++)
        {
            Assert.Equal(LibraryReasons.ProviderUnavailable, (await MatchAsync(Film($"Film {film}", 2000), session)).Reason);
        }

        Assert.Equal(3, _providers.Questions);
    }

    [Fact]
    public async Task Without_a_provider_the_name_of_a_film_is_a_proposal_and_a_series_needs_one()
    {
        _providers.Status = MetadataAnswerStatus.NoProvider;

        var film = await MatchAsync(Film("Copper Sky", 2011));
        Assert.Equal((false, LibraryMatchSource.FileName, LibraryReasons.NoProvider), (film.IsConfident, film.Source, film.Reason));
        Assert.Equal(("Copper Sky", 2011), (film.Target!.Title, film.Target.Year));

        var series = await MatchAsync(Series("Dockside", null));
        Assert.Equal((LibraryReasons.NoProvider, null), (series.Reason, series.Target));
    }

    [Fact]
    public async Task One_title_is_asked_about_once_and_a_person_is_shown_few_answers()
    {
        for (var film = 0; film < 12; film++)
        {
            _providers.Knows("tmdb", $"{film}", "Copper Sky", 1980 + film);
        }

        var session = Session();
        var first = await MatchAsync(Film("Copper Sky", null), session);
        await MatchAsync(Film("copper sky", null), session);

        Assert.Equal(LibraryMatchSession.MaxCandidates, first.Candidates.Count);
        Assert.Equal(1, _providers.Questions);
    }

    private LibraryMatchSession Session() => new(
        _works,
        new Dictionary<(LibraryFileKind, string, int?), LibraryTarget>(),
        _providers,
        NullLogger.Instance);

    private Task<LibraryMatch> MatchAsync(LibraryNameReading name, LibraryMatchSession? session = null) =>
        (session ?? Session()).MatchAsync(name, () => Task.FromResult<IReadOnlyList<LibraryExternalId>>([]));

    private static LibraryNameReading Film(string title, int? year, params LibraryExternalId[] ids) =>
        new(LibraryFileKind.Movie, title, LibraryTitles.KeyOf(title), year, null, [], [], null, null, null, ids);

    private static LibraryNameReading Series(string title, int? year) =>
        new(LibraryFileKind.Series, title, LibraryTitles.KeyOf(title), year, 1, [1], [], null, null, null, []);

    /// <summary>Providers that answer with every title that shares a word, as real ones do.</summary>
    private sealed class ScriptedProviders : IMetadataIdentification
    {
        private readonly List<MetadataCandidate> _titles = [];

        public MetadataAnswerStatus Status { get; set; } = MetadataAnswerStatus.Answered;

        public int Questions { get; private set; }

        public void Knows(
            string provider, string id, string title, int year,
            MetadataMediaKind kind = MetadataMediaKind.Movie, string? original = null, string? imdb = null) =>
            _titles.Add(new MetadataCandidate(provider, kind, id, title, year, Overview: null, ImdbId: imdb, OriginalTitle: original));

        public Task<MetadataAnswer> SearchAsync(string term, int? year, MetadataMediaKind kind, CancellationToken cancellationToken = default)
        {
            var words = LibraryTitles.KeyOf(term)!.Split(' ');
            return AnswerAsync(title => title.Kind == kind
                && (year is null || title.Year == year)
                && words.Any(word => $" {LibraryTitles.KeyOf(title.Title)} {LibraryTitles.KeyOf(title.OriginalTitle)} ".Contains($" {word} ", StringComparison.Ordinal)));
        }

        public Task<MetadataAnswer> FindByIdAsync(string idProvider, string value, MetadataMediaKind kind, CancellationToken cancellationToken = default) =>
            AnswerAsync(title => title.Kind == kind
                && ((title.Provider == idProvider && title.ExternalId == value) || (idProvider == "imdb" && title.ImdbId == value)));

        private Task<MetadataAnswer> AnswerAsync(Func<MetadataCandidate, bool> isAnswer)
        {
            Questions++;
            return Task.FromResult(new MetadataAnswer(Status, Status == MetadataAnswerStatus.Answered ? [.. _titles.Where(isAnswer)] : []));
        }
    }
}
