using Cinomni.Metadata.Application;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Metadata.Tests;

/// <summary>
/// A TMDB movie record names its IMDb id at the top level, where a series keeps it under
/// <c>external_ids</c>. The adapter read only the series shape, so no movie ever carried an IMDb id:
/// every Torznab search for a film went out by text alone, and OpenSubtitles never got the key it
/// matches films on.
/// </summary>
public sealed class TmdbMovieExternalIdsTests
{
    private const string BaseAddress = "https://tmdb.example/";

    private static string Movie(string imdbJson) => $$"""
        {
          "id": 329865,
          "imdb_id": {{imdbJson}},
          "title": "Fake Arrival",
          "original_title": "Fake Arrival",
          "release_date": "2016-11-10",
          "runtime": 116,
          "original_language": "en"
        }
        """;

    [Fact]
    public async Task A_movie_carries_its_imdb_id_and_its_own_tmdb_id()
    {
        var result = await FetchAsync(Movie("\"tt9000329\""));

        Assert.NotNull(result?.ExternalIds);
        Assert.Equal("tt9000329", result.ExternalIds.ImdbId);
        Assert.Equal("329865", result.ExternalIds.TmdbId);
        Assert.Null(result.ExternalIds.TvdbId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public async Task A_movie_tmdb_has_not_linked_to_imdb_carries_no_imdb_id(string imdbJson)
    {
        var result = await FetchAsync(Movie(imdbJson));

        Assert.NotNull(result);
        Assert.Null(result.ExternalIds?.ImdbId);
        // Its own id is still a cross-reference worth carrying.
        Assert.Equal("329865", result.ExternalIds?.TmdbId);
    }

    private static async Task<ProviderMetadataResult?> FetchAsync(string body)
    {
        var handler = new FakeHttpMessageHandler().Respond("movie/329865?", body);
        var source = new TmdbMetadataSource(
            handler.CreateClient(BaseAddress),
            new TmdbProviderOptions { ApiKey = "fake-key", BaseAddress = BaseAddress },
            new DisabledProviderNotice(NullLogger<DisabledProviderNotice>.Instance),
            NullLogger<TmdbMetadataSource>.Instance);
        return await source.FetchAsync("329865", MetadataMediaKind.Movie);
    }
}
