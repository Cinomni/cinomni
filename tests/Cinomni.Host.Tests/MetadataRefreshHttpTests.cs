using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Cinomni.Metadata.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// "Refresh metadata" is a person asking for a fetch now. Its route queued the same command the
/// scheduler queues, so the refresh TTL applied to it: for seven days after a title was added, the
/// button answered "queued" and fetched nothing. This suite pins that the route asks for a forced
/// refresh, which the refresh service runs within the TTL and a failure's backoff.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class MetadataRefreshHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_metadata_refresh_http";

    private readonly CannedHttpTransport _tmdb = new("{}");
    private readonly RecordedLogs _logs = new();

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _token = null!;

    public async Task InitializeAsync()
    {
        _app = await MetadataSearchHttpTestHost.StartAsync(Database, _tmdb, _logs);
        _client = _app.GetTestClient();
        _token = await MetadataSearchHttpTests.SignInAsync(_app, "operator");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _tmdb.Dispose();
    }

    [Fact]
    public async Task The_refresh_route_queues_a_forced_refresh()
    {
        var workId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/metadata/refresh")
        {
            Content = JsonContent.Create(new { workId, provider = "tmdb", externalId = "329865" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        await using var scope = _app.Services.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var payload = await operations.Commands
            .Where(command => command.CommandType == MetadataCommandNames.RefreshMetadata)
            .Select(command => command.Payload)
            .SingleAsync();

        using var queued = JsonDocument.Parse(payload);
        Assert.Equal(workId, queued.RootElement.GetProperty("workId").GetGuid());
        Assert.True(queued.RootElement.GetProperty("force").GetBoolean());
    }
}
