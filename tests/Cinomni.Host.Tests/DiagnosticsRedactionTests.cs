using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The diagnostic report is something an operator pastes into a public issue. These tests plant a
/// recognisable value of every kind that must not travel (a secret in configuration and in the database,
/// an absolute path, an account name, an e-mail address, an indexer URL, an address, a media title) in
/// the places the application reads them from, and then read the whole report looking for any of them.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class DiagnosticsRedactionTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_diagnostics_http";
    private const string MasterKey = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";

    private const string PathSegment = "sentinel-private-layout";
    private const string ConfigSecret = "sentinel-config-secret-3b71";
    private const string TokenSecret = "sentinel-control-token-9a20";
    private const string StoredSecret = "sentinel-stored-secret-e54c";
    private const string CredentialSecret = "sentinel-indexer-credential-0d8f";
    private const string AccountName = "sentinel-account-name";
    private const string Email = "sentinel.person@example.invalid";
    private const string IndexerHost = "tracker.sentinel.invalid";
    private const string Address = "10.77.88.99";
    private const string MediaTitle = "Sentinel Movie Title";
    private const string WebhookHost = "hooks.sentinel.invalid";

    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        var name = Cinomni.Operations.Settings.SecretMasterKey.EnvironmentVariableName;
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, MasterKey);
            var root = Path.Combine(Path.GetTempPath(), $"cinomni-diag-{Guid.NewGuid():N}", PathSegment);
            _host = await InstallationTestHost.StartAsync(
                Database,
                root: root,
                configuration: new Dictionary<string, string?>
                {
                    ["Metadata:Tvdb:ApiKey"] = ConfigSecret,
                    ["Downloads:Sidecar:ControlToken"] = TokenSecret,
                    ["Downloads:Sidecar:Address"] = $"http://{Address}:5000",
                });
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }

        _admin = (await _host.SignInAsync(AccountName, UserRole.Administrator)).Token;
        _member = (await _host.SignInAsync(Email, UserRole.Member)).Token;

        await PlantAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Only_an_administrator_may_read_it()
    {
        using var anonymous = await _host.SendAsync(HttpMethod.Get, "/api/operations/diagnostics", null);
        using var member = await _host.SendAsync(HttpMethod.Get, "/api/operations/diagnostics", _member);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
    }

    [Fact]
    public async Task Nothing_planted_in_configuration_or_the_database_appears_in_the_report()
    {
        var body = await ReadAsync();

        var forbidden = new[]
        {
            ConfigSecret, TokenSecret, StoredSecret, CredentialSecret, AccountName, Email, IndexerHost, Address,
            MediaTitle, WebhookHost, PathSegment, _host.Root, Path.GetTempPath().TrimEnd('/'), "/tmp", "/home", "/srv", "/var", "/dev/shm",
            "sentinel",
        };

        foreach (var value in forbidden)
        {
            Assert.DoesNotContain(value, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_report_says_what_an_operator_needs_without_the_values()
    {
        var report = JsonDocument.Parse(await ReadAsync()).RootElement;

        Assert.False(string.IsNullOrEmpty(report.GetProperty("version").GetString()));
        Assert.True(report.GetProperty("uptimeSeconds").GetDouble() >= 0);
        Assert.True(report.TryGetProperty("readiness", out _));
        Assert.NotEmpty(report.GetProperty("storage").GetProperty("areas").EnumerateArray());
        Assert.Equal(2, report.GetProperty("counts").GetProperty("accounts").GetInt32());
        Assert.Equal(1, report.GetProperty("counts").GetProperty("indexers").GetInt32());

        // A secret setting is reported as supplied, by where it came from, never by what it is.
        var tvdb = Assert.Single(
            report.GetProperty("settings").EnumerateArray(), s => s.GetProperty("key").GetString() == "metadata.tvdb.apiKey");
        Assert.True(tvdb.GetProperty("isSet").GetBoolean());
        Assert.Equal("file", tvdb.GetProperty("source").GetString());
        Assert.All(report.GetProperty("settings").EnumerateArray(), s => Assert.Equal(3, s.EnumerateObject().Count()));

        // A failed command is reported by type and code. A code survives; free text does not.
        var failed = report.GetProperty("failedCommands").EnumerateArray().ToList();
        var coded = Assert.Single(failed, f => f.GetProperty("type").GetString() == "diagnostics.coded");
        Assert.Equal("tracker.timeout", Assert.Single(coded.GetProperty("errorCodes").EnumerateArray()).GetString());
        var free = Assert.Single(failed, f => f.GetProperty("type").GetString() == "diagnostics.free_text");
        Assert.Equal("unclassified", Assert.Single(free.GetProperty("errorCodes").EnumerateArray()).GetString());
    }

    private async Task<string> ReadAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/diagnostics", _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task PlantAsync()
    {
        using var setting = await _host.SendAsync(HttpMethod.Put, "/api/operations/settings/metadata.tmdb.apiKey", _admin,
            new { value = StoredSecret, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, setting.StatusCode);

        using var indexer = await _host.SendAsync(HttpMethod.Post, "/api/discovery/indexers", _admin, new
        {
            name = $"{MediaTitle} indexer",
            protocol = 1,
            baseUrl = $"https://{IndexerHost}/api",
            priority = 10,
            credential = new { secret = CredentialSecret },
        });
        Assert.Equal(HttpStatusCode.Created, indexer.StatusCode);

        using var channel = await _host.SendAsync(HttpMethod.Post, "/api/notifications/channels", _admin,
            new { kind = 1, name = $"{MediaTitle} channel", target = $"https://{WebhookHost}/token" });
        Assert.Equal(HttpStatusCode.Created, channel.StatusCode);

        using var collection = await _host.SendAsync(HttpMethod.Post, "/api/catalog/collections", _admin,
            new { name = MediaTitle, kind = 1, accessMode = 1 });
        Assert.True(collection.IsSuccessStatusCode, await collection.Content.ReadAsStringAsync());

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        db.Commands.Add(Failed("diagnostics.coded", "tracker.timeout"));
        db.Commands.Add(Failed(
            "diagnostics.free_text",
            $"Could not reach http://{Address}:5000 for {MediaTitle} ({Email}) at {_host.Root}/library: {ConfigSecret}"));
        await db.SaveChangesAsync();
    }

    private static QueuedCommand Failed(string type, string error) => new()
    {
        Id = Guid.NewGuid(),
        CommandType = type,
        Payload = $"{{\"title\":\"{MediaTitle}\",\"path\":\"/srv/{PathSegment}\",\"secret\":\"{ConfigSecret}\"}}",
        IdempotencyKey = Guid.NewGuid().ToString("N"),
        State = CommandState.Failed,
        Attempts = 3,
        MaxAttempts = 3,
        QueuedAt = DateTimeOffset.UtcNow,
        LastAttemptAt = DateTimeOffset.UtcNow,
        Error = error,
    };
}
