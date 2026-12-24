using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Cinomni.Acquisition;
using Cinomni.Acquisition.Api;
using Cinomni.Acquisition.Contracts;
using Cinomni.Identity;
using Cinomni.Identity.Application;
using Cinomni.Identity.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cinomni.Host.Tests;

/// <summary>
/// The goal detail the activity view reads and the retry it sends, through the mapped routes. A forgotten
/// projection compiles, so this reads the JSON: the release an attempt tried has to arrive named.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class AcquisitionIntentHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_acquisition_intent_http";

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private Guid _intentId;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOperations(
            $"Host=localhost;Port=5442;Database={Database};Username=cinomni;Password=cinomni_dev");
        builder.Services.AddIdentityModule();
        builder.Services.AddIdentityAuthentication();
        builder.Services.AddAcquisitionModule();

        _app = builder.Build();
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            await operations.Database.EnsureDeletedAsync();
            await operations.Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
        }

        await _app.Services.MigrateAcquisitionAsync();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapAcquisitionEndpoints();
        await _app.StartAsync();

        string token;
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var admin = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>()
                .CreateAdminAsync("operator", "correct horse battery staple");
            Assert.True(admin.IsSuccess, admin.IsFailure ? admin.Error.Message : null);
            token = (await scope.ServiceProvider.GetRequiredService<ISessionService>().IssueAsync(admin.Value)).Token;

            var commands = scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>();
            var targetId = Guid.NewGuid();
            _intentId = (await commands.CreateIntentAsync(targetId, Guid.NewGuid(), "All")).Value;
            await commands.SelectCandidateAsync(
                Guid.NewGuid(),
                targetId,
                "definition:D8DE5001",
                "http://cache.example/t.torrent",
                release: new AttemptRelease("World.War.Z.2013.1080p", "Example Indexer", 304, 12));
        }

        _client = _app.GetTestClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task An_attempt_names_the_release_it_tried_with_its_indexer_and_swarm()
    {
        var detail = await _client.GetFromJsonAsync<JsonElement>($"/api/acquisition/intents/{_intentId}");

        var release = detail.GetProperty("attempts")[0].GetProperty("release");
        Assert.Equal("World.War.Z.2013.1080p", release.GetProperty("title").GetString());
        Assert.Equal("Example Indexer", release.GetProperty("indexerName").GetString());
        Assert.Equal(304, release.GetProperty("seeders").GetInt32());
        Assert.Equal(12, release.GetProperty("leechers").GetInt32());
    }

    [Fact]
    public async Task A_goal_with_a_download_in_flight_cannot_be_retried_and_says_why()
    {
        var refused = await _client.PostAsync($"/api/acquisition/intents/{_intentId}/retry", content: null);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AcquisitionErrors.NotRetryable, body.GetProperty("error").GetString());

        var unknown = await _client.PostAsync($"/api/acquisition/intents/{Guid.NewGuid()}/retry", content: null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task A_page_of_goals_holds_the_states_asked_for_newest_first_with_how_many_there_are()
    {
        // Arrange — four goals being searched for, next to the one with a download in flight.
        var searching = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            searching.Add((await CreateGoalAsync()).ToString());
        }

        searching.Reverse();

        // Act
        var first = await PageAsync("state=Requested&state=Searching&limit=3");
        var second = await PageAsync("state=Requested&state=Searching&limit=3&offset=3");
        var inFlight = await PageAsync("state=downloading&state=CandidateSelected");
        var closed = await PageAsync("state=Available&state=Cancelled");
        var every = await PageAsync(string.Empty);

        // Assert — in the order of the whole list, and counted whole on every page.
        Assert.Equal(searching.Take(3), Ids(first));
        Assert.Equal(searching.Skip(3), Ids(second));
        Assert.Equal((4, 4), (Total(first), Total(second)));
        Assert.Equal([_intentId.ToString()], Ids(inFlight));
        Assert.Equal((0, 0), (Ids(closed).Count, Total(closed)));
        var whole = await _client.GetFromJsonAsync<JsonElement>("/api/acquisition/intents");
        Assert.Equal(whole.EnumerateArray().Select(Id), Ids(every));
    }

    [Theory]
    [InlineData("state=Nonsense")]
    [InlineData("state=5")]
    [InlineData("state=Searching&state=")]
    public async Task A_state_that_does_not_exist_is_refused_rather_than_read_as_every_goal(string query)
    {
        var refused = await _client.GetAsync($"/api/acquisition/intents/page?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(
            "acquisition.invalid_filter",
            (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Goals_can_be_asked_for_by_id_and_only_so_many_at_once()
    {
        var other = await CreateGoalAsync();
        await CreateGoalAsync();

        var found = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/acquisition/intents/by-ids?ids={_intentId}&ids={Guid.NewGuid()}&ids={other}");
        Assert.Equal([other.ToString(), _intentId.ToString()], found.EnumerateArray().Select(Id));

        var tooMany = string.Join('&', Enumerable.Range(0, IntentPaging.MaxIds + 1).Select(_ => $"ids={Guid.NewGuid()}"));
        var refused = await _client.GetAsync($"/api/acquisition/intents/by-ids?{tooMany}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
    }

    private static string Id(JsonElement goal) => goal.GetProperty("id").GetString()!;

    private static List<string> Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(Id)];

    private static int Total(JsonElement page) => page.GetProperty("total").GetInt32();

    private async Task<JsonElement> PageAsync(string query) =>
        await _client.GetFromJsonAsync<JsonElement>($"/api/acquisition/intents/page?{query}");

    private async Task<Guid> CreateGoalAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>()
            .CreateIntentAsync(Guid.NewGuid(), Guid.NewGuid(), "All")).Value;
    }
}
