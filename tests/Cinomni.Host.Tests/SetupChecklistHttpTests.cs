using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Import;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The first-run checklist over the real installation: who may read and change it, that a step is done
/// only because the installation says so, that what the operator decided survives a restart, and that
/// "I only want to play my own media" skips the acquisition side and can be taken back.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class SetupChecklistHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_setup_http";

    private static readonly string[] Acquisition = ["sources", "engine", "profile", "subtitles"];

    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private string _member = null!;
    private string _root = null!;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"cinomni-setup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "library"));
        await StartAsync(keepDatabase: false);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task StartAsync(bool keepDatabase)
    {
        _host = await InstallationTestHost.StartAsync(Database, root: _root, keepDatabase: keepDatabase);
        await _host.Services.IsLibraryClearAsync();
        if (!keepDatabase)
        {
            _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
            _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
        }
    }

    [Fact]
    public async Task Only_an_administrator_may_read_or_change_it()
    {
        foreach (var (method, uri, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, "/api/operations/setup", null),
            (HttpMethod.Put, "/api/operations/setup/adoption", new { skipped = true }),
        })
        {
            using var anonymous = await _host.SendAsync(method, uri, null, body);
            using var member = await _host.SendAsync(method, uri, _member, body);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        }

        Assert.Equal("todo", StateOf(await ReadAsync(), "adoption"));
    }

    [Fact]
    public async Task A_new_installation_shows_what_is_true_of_it_with_a_reason_for_what_is_not()
    {
        var setup = await ReadAsync();

        Assert.False(setup.GetProperty("playbackOnly").GetBoolean());
        Assert.False(setup.GetProperty("complete").GetBoolean());
        Assert.Equal(
            new[] { "storage", "secrets", "metadata", "backups", "second_factor", "adoption", "sources", "engine", "profile", "subtitles" },
            setup.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetString()!).ToArray());

        Assert.Equal("done", StateOf(setup, "storage"));
        Assert.Equal("done", StateOf(setup, "profile"));

        // TVmaze is on by default and needs no key, but it knows no films.
        Assert.Equal("metadata.series_only", ReasonOf(setup, "metadata"));

        var adoption = Step(setup, "adoption");
        Assert.Equal("todo", adoption.GetProperty("state").GetString());
        Assert.Equal("library.empty", adoption.GetProperty("reason").GetString());
        Assert.Equal("/console/library", adoption.GetProperty("link").GetString());

        Assert.Equal("downloads.egress_not_configured", Step(setup, "engine").GetProperty("reason").GetString());
        Assert.Equal("account.no_second_factor", Step(setup, "second_factor").GetProperty("reason").GetString());
        Assert.Equal("discovery.no_indexer", Step(setup, "sources").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, Step(setup, "storage").GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task A_folder_that_was_added_and_not_finished_says_what_is_left_to_do()
    {
        var now = DateTimeOffset.UtcNow;
        var folder = LibraryRoot.Create(LibraryRootKind.Adopted, "Old films", Path.Combine(_root, "media"), autoAdopt: false, now);
        var scan = LibraryScan.Request(folder.Id, LibraryScanTrigger.Manual, requestedBy: null, expected: null, missingConfirmed: false, now);
        await SaveAsync(db => { db.Add(folder); db.Add(scan); });
        Assert.Equal("library.scanning", ReasonOf(await ReadAsync(), "adoption"));

        await SaveAsync(db =>
        {
            db.LibraryScans.Remove(db.LibraryScans.Single());
            db.Add(LibraryFile.Create(folder.Id, "Copper Sky (2011).mkv", LibraryFileState.NeedsReview, now));
        });
        Assert.Equal("library.awaiting_review", ReasonOf(await ReadAsync(), "adoption"));
        Assert.Equal("todo", StateOf(await ReadAsync(), "adoption"));
    }

    private async Task SaveAsync(Action<ImportDbContext> change)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private static string? ReasonOf(JsonElement setup, string id) => Step(setup, id).GetProperty("reason").GetString();

    [Fact]
    public async Task A_missing_library_folder_is_a_step_to_do_with_its_reason()
    {
        Directory.Delete(Path.Combine(_root, "library"));
        await _host.StopAsync();
        await StartAsync(keepDatabase: true);

        var storage = Step(await ReadAsync(), "storage");

        Assert.Equal("todo", storage.GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Null, storage.GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task A_step_can_be_skipped_and_taken_up_again_but_not_every_step_can_be_skipped()
    {
        var skipped = await PutAsync("adoption", skipped: true);
        Assert.Equal("skipped", StateOf(skipped, "adoption"));
        Assert.Equal("library.empty", Step(skipped, "adoption").GetProperty("reason").GetString());

        var restored = await PutAsync("adoption", skipped: false);
        Assert.Equal("todo", StateOf(restored, "adoption"));

        using var storage = await _host.SendAsync(HttpMethod.Put, "/api/operations/setup/storage", _admin, new { skipped = true });
        using var unknown = await _host.SendAsync(HttpMethod.Put, "/api/operations/setup/nonsense", _admin, new { skipped = true });
        Assert.Equal(HttpStatusCode.BadRequest, storage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Playing_only_skips_the_acquisition_steps_and_can_be_taken_back()
    {
        var playing = await PutAsync("playback_only", skipped: true);

        Assert.True(playing.GetProperty("playbackOnly").GetBoolean());
        foreach (var id in new[] { "sources", "engine", "subtitles" })
        {
            Assert.Equal("skipped", StateOf(playing, id));
        }

        // Nothing outside the acquisition side is touched.
        Assert.Equal("todo", StateOf(playing, "adoption"));

        var back = await PutAsync("playback_only", skipped: false);

        Assert.False(back.GetProperty("playbackOnly").GetBoolean());
        foreach (var id in new[] { "sources", "engine", "subtitles" })
        {
            Assert.Equal("todo", StateOf(back, id));
        }
    }

    [Fact]
    public async Task Done_comes_from_what_is_true_and_never_from_a_decision()
    {
        await PutAsync("playback_only", skipped: true);
        await PutAsync("sources", skipped: true);

        using var added = await _host.SendAsync(HttpMethod.Post, "/api/discovery/indexers", _admin, new
        {
            name = "Local indexer",
            protocol = 1,
            baseUrl = "https://indexer.example.invalid",
            priority = 10,
        });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);

        Assert.Equal("done", StateOf(await ReadAsync(), "sources"));
    }

    [Fact]
    public async Task What_the_operator_decided_survives_a_restart()
    {
        await PutAsync("playback_only", skipped: true);
        await PutAsync("adoption", skipped: true);
        await _host.StopAsync();

        await StartAsync(keepDatabase: true);
        var setup = await ReadAsync();

        Assert.True(setup.GetProperty("playbackOnly").GetBoolean());
        Assert.Equal("skipped", StateOf(setup, "adoption"));
        Assert.Equal("skipped", StateOf(setup, "sources"));
    }

    [Fact]
    public async Task A_decision_is_in_the_activity_log_with_who_made_it()
    {
        await PutAsync("adoption", skipped: true);

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items");

        var line = Assert.Single(items.EnumerateArray(), i => i.GetProperty("action").GetString() == "setup.step_skipped");
        Assert.Equal("adoption", line.GetProperty("subjectId").GetString());
        Assert.NotEqual(JsonValueKind.Null, line.GetProperty("actorId").ValueKind);
    }

    private async Task<JsonElement> ReadAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/setup", _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<JsonElement> PutAsync(string step, bool skipped)
    {
        using var response = await _host.SendAsync(HttpMethod.Put, $"/api/operations/setup/{step}", _admin, new { skipped });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static JsonElement Step(JsonElement setup, string id) =>
        setup.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    private static string? StateOf(JsonElement setup, string id) => Step(setup, id).GetProperty("state").GetString();
}
