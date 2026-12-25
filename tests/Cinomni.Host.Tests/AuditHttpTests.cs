using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The activity log over the real installation: who may read it, that the administrative changes made
/// through the real routes leave a line naming the actor, that the lines page without repeating, that
/// they survive a restart, and, the part that matters most, that no secret ever reaches a row.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class AuditHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_audit_http";
    private const string MasterKey = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";

    private const string PasswordSentinel = "sentinel-password-7f3a-never-logged";
    private const string CredentialSentinel = "sentinel-indexer-key-91bc-never-logged";
    private const string WebhookSentinel = "https://hooks.sentinel.invalid/api/webhooks/42/sentinel-token-5d1e";
    private const string SettingSentinel = "sentinel-tmdb-key-c04d-never-logged";

    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private Guid _adminId;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        _host = await StartAsync(keepDatabase: false);
        (_adminId, _admin) = await _host.SignInAsync("operator", UserRole.Administrator);
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static async Task<InstallationTestHost> StartAsync(bool keepDatabase, string? root = null)
    {
        // The cipher is composed from the environment once, at start; the key is put back straight away.
        var name = SecretMasterKey.EnvironmentVariableName;
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, MasterKey);
            return await InstallationTestHost.StartAsync(Database, root: root, keepDatabase: keepDatabase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    public async Task Only_an_administrator_may_read_the_log()
    {
        using var anonymous = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", null);
        using var member = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _member);
        using var admin = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }

    [Fact]
    public async Task Account_changes_leave_a_line_naming_who_did_it()
    {
        using var created = await _host.SendAsync(HttpMethod.Post, "/api/identity/users", _admin,
            new { username = "guest", password = PasswordSentinel, role = (int)UserRole.Member });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var guestId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("userId").GetString()!;

        using var role = await _host.SendAsync(HttpMethod.Put, $"/api/identity/users/{guestId}/role", _admin,
            new { role = (int)UserRole.Member });
        using var disabled = await _host.SendAsync(HttpMethod.Put, $"/api/identity/users/{guestId}/disabled", _admin,
            new { disabled = true });
        Assert.Equal(HttpStatusCode.NoContent, role.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);

        var items = await ReadAllAsync();
        foreach (var action in new[] { "account.created", "account.role_changed", "account.disabled" })
        {
            var line = Assert.Single(items, i => i.GetProperty("action").GetString() == action);
            Assert.Equal(_adminId.ToString(), line.GetProperty("actorId").GetString());
            Assert.Equal(guestId, line.GetProperty("subjectId").GetString());
            Assert.Equal("Succeeded", line.GetProperty("outcome").GetString());
        }
    }

    [Fact]
    public async Task A_failed_change_leaves_no_line()
    {
        using var refused = await _host.SendAsync(HttpMethod.Put, $"/api/identity/users/{Guid.NewGuid()}/disabled", _admin,
            new { disabled = true });
        Assert.False(refused.IsSuccessStatusCode);

        Assert.DoesNotContain(await ReadAllAsync(), i => i.GetProperty("action").GetString() == "account.disabled");
    }

    [Fact]
    public async Task Settings_indexers_and_channels_are_logged_and_no_secret_reaches_a_row()
    {
        using var setting = await _host.SendAsync(HttpMethod.Put, "/api/operations/settings/metadata.tmdb.apiKey", _admin,
            new { value = SettingSentinel, expectedVersion = 0 });
        using var indexer = await _host.SendAsync(HttpMethod.Post, "/api/discovery/indexers", _admin, new
        {
            name = "Sentinel indexer",
            protocol = 1,
            baseUrl = "https://indexer.sentinel.invalid",
            priority = 10,
            credential = new { secret = CredentialSentinel },
        });
        using var channel = await _host.SendAsync(HttpMethod.Post, "/api/notifications/channels", _admin,
            new { kind = 1, name = "Sentinel channel", target = WebhookSentinel });
        using var password = await _host.SendAsync(HttpMethod.Post, "/api/identity/users", _admin,
            new { username = "another", password = PasswordSentinel, role = (int)UserRole.Member });

        Assert.Equal(HttpStatusCode.OK, setting.StatusCode);
        Assert.Equal(HttpStatusCode.Created, indexer.StatusCode);
        Assert.Equal(HttpStatusCode.Created, channel.StatusCode);
        Assert.Equal(HttpStatusCode.Created, password.StatusCode);

        var items = await ReadAllAsync();
        Assert.Contains(items, i => i.GetProperty("action").GetString() == "indexer.added");
        Assert.Contains(items, i => i.GetProperty("action").GetString() == "channel.added");
        Assert.Contains(items, i => i.GetProperty("source").GetString() == "setting"
            && i.GetProperty("subjectId").GetString() == "metadata.tmdb.apiKey");

        // What the log serves, and what is stored, in every table that could hold a line.
        var served = string.Join('\n', items.Select(i => i.GetRawText()));
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var stored = string.Join('\n',
            (await db.AdminAudit.AsNoTracking().ToListAsync()).Select(r => JsonSerializer.Serialize(r)));
        stored += string.Join('\n', (await db.SettingAudits.AsNoTracking().ToListAsync()).Select(r => JsonSerializer.Serialize(r)));

        foreach (var sentinel in new[] { PasswordSentinel, CredentialSentinel, WebhookSentinel, SettingSentinel, "hooks.sentinel", "indexer.sentinel" })
        {
            Assert.DoesNotContain(sentinel, served, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, stored, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_log_pages_without_repeating_a_line_and_refuses_a_cursor_it_did_not_issue()
    {
        for (var i = 0; i < 7; i++)
        {
            using var response = await _host.SendAsync(HttpMethod.Post, "/api/notifications/channels", _admin,
                new { kind = 1, name = $"channel-{i}", target = $"https://example.invalid/{i}" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var ids = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var uri = "/api/operations/audit?limit=3" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
            var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            var items = page.GetProperty("items").EnumerateArray().ToList();
            Assert.True(items.Count <= 3);
            ids.AddRange(items.Select(i => i.GetProperty("id").GetString()!));
            cursor = page.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 20);

        Assert.True(pages >= 3);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.True(ids.Count >= 7);

        using var bad = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit?cursor=not-a-cursor", _admin);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task The_log_survives_a_restart()
    {
        using var channel = await _host.SendAsync(HttpMethod.Post, "/api/notifications/channels", _admin,
            new { kind = 1, name = "kept", target = "https://example.invalid/kept" });
        Assert.Equal(HttpStatusCode.Created, channel.StatusCode);
        var root = _host.Root;
        await _host.StopAsync();

        _host = await StartAsync(keepDatabase: true, root);
        using var read = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Contains(await ReadAllAsync(), i => i.GetProperty("action").GetString() == "channel.added");
    }

    private async Task<List<JsonElement>> ReadAllAsync()
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var uri = "/api/operations/audit?limit=200" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
            all.AddRange(page.GetProperty("items").EnumerateArray());
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        return all;
    }
}
