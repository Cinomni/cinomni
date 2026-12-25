using System.Net;
using Cinomni.Metadata.Application;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Metadata.Tests;

/// <summary>
/// Identifying a file asks two things a search on a screen does not: whether everybody answered, and which
/// title an id belongs to. Both are pinned here against scripted HTTP responses.
/// </summary>
public sealed class MetadataIdentificationTests
{
    private const string BaseAddress = "https://provider.example/";

    private readonly FakeHttpMessageHandler _handler = new();

    private TmdbMetadataSource Tmdb(string apiKey = "fake-key") => new(
        _handler.CreateClient(BaseAddress),
        new TmdbProviderOptions { ApiKey = apiKey, BaseAddress = BaseAddress },
        new DisabledProviderNotice(NullLogger<DisabledProviderNotice>.Instance),
        NullLogger<TmdbMetadataSource>.Instance);

    private TvMazeMetadataSource TvMaze() =>
        new(_handler.CreateClient(BaseAddress), NullLogger<TvMazeMetadataSource>.Instance);

    private static IMetadataIdentification Identify(params IMetadataSource[] sources) =>
        new MetadataSearchService(sources, new MetadataOptions(), NullLogger<MetadataSearchService>.Instance);

    [Fact]
    public async Task A_provider_that_fails_is_reported_and_not_mistaken_for_an_empty_answer()
    {
        _handler.RespondWithStatus("search/movie", HttpStatusCode.ServiceUnavailable);

        var answer = await Identify(Tmdb()).SearchAsync("The Quiet Mill", 1999, MetadataMediaKind.Movie);

        Assert.Equal(MetadataAnswerStatus.Unavailable, answer.Status);
        Assert.Empty(answer.Candidates);
    }

    [Fact]
    public async Task A_provider_that_knows_no_such_title_has_answered()
    {
        _handler.Respond("search/movie", """{ "results": [] }""");

        var answer = await Identify(Tmdb()).SearchAsync("The Quiet Mill", 1999, MetadataMediaKind.Movie);

        Assert.Equal(MetadataAnswerStatus.Answered, answer.Status);
    }

    [Fact]
    public async Task With_nobody_to_ask_the_answer_says_so()
    {
        var search = await Identify(Tmdb(apiKey: "")).SearchAsync("The Quiet Mill", 1999, MetadataMediaKind.Movie);
        var lookup = await Identify(TvMaze()).FindByIdAsync("tmdb", "42", MetadataMediaKind.Movie);

        Assert.Equal(MetadataAnswerStatus.NoProvider, search.Status);
        Assert.Equal(MetadataAnswerStatus.NoProvider, lookup.Status);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task An_id_is_looked_up_with_whoever_numbers_it()
    {
        _handler.Respond("movie/42?", """{ "id": 42, "title": "The Quiet Mill", "release_date": "1999-04-02" }""");

        var answer = await Identify(Tmdb()).FindByIdAsync("tmdb", "42", MetadataMediaKind.Movie);

        var found = Assert.Single(answer.Candidates);
        Assert.Equal(("tmdb", "42", "The Quiet Mill", 1999), (found.Provider, found.ExternalId, found.Title, found.Year));
    }

    [Fact]
    public async Task An_imdb_id_is_resolved_to_the_providers_own_record()
    {
        _handler.Respond("find/tt0000042?", """
            { "movie_results": [ { "id": 42, "title": "The Quiet Mill", "release_date": "1999-04-02" } ], "tv_results": [] }
            """);

        var answer = await Identify(Tmdb()).FindByIdAsync("imdb", "tt0000042", MetadataMediaKind.Movie);

        var found = Assert.Single(answer.Candidates);
        Assert.Equal("42", found.ExternalId);
        Assert.Equal("tt0000042", found.ImdbId);
        Assert.Contains("external_source=imdb_id", Assert.Single(_handler.Requests), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_id_nobody_knows_is_an_answer_and_a_failure_is_not()
    {
        var unknown = await Identify(Tmdb()).FindByIdAsync("tmdb", "999", MetadataMediaKind.Movie);
        _handler.RespondWithStatus("movie/1000", HttpStatusCode.BadGateway);
        var failed = await Identify(Tmdb()).FindByIdAsync("tmdb", "1000", MetadataMediaKind.Movie);

        Assert.Equal(MetadataAnswerStatus.Answered, unknown.Status);
        Assert.Empty(unknown.Candidates);
        Assert.Equal(MetadataAnswerStatus.Unavailable, failed.Status);
    }

    [Fact]
    public async Task TvMaze_reads_the_show_off_the_redirect_and_nothing_else_of_its_address()
    {
        _handler
            .Redirect("lookup/shows?thetvdb=7001", "https://elsewhere.example/shows/12")
            .Respond("shows/12", """
                { "id": 12, "name": "Harbour Lights", "premiered": "2011-09-01", "externals": { "thetvdb": 7001 } }
                """);

        var answer = await Identify(TvMaze()).FindByIdAsync("tvdb", "7001", MetadataMediaKind.Series);

        var found = Assert.Single(answer.Candidates);
        Assert.Equal(("tvmaze", "12", "Harbour Lights", 2011), (found.Provider, found.ExternalId, found.Title, found.Year));
        Assert.Equal(["/lookup/shows?thetvdb=7001", "/shows/12"], _handler.Requests);
    }

    [Fact]
    public async Task TvMaze_ignores_a_redirect_that_names_no_show()
    {
        _handler.Redirect("lookup/shows", "https://elsewhere.example/../../etc");

        var answer = await Identify(TvMaze()).FindByIdAsync("imdb", "tt0000099", MetadataMediaKind.Series);

        Assert.Empty(answer.Candidates);
        Assert.Single(_handler.Requests);
    }
}
