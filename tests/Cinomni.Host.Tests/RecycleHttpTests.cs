using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Import;
using Cinomni.Import.Application;
using Cinomni.Import.Messaging;
using Cinomni.Kernel.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Host.Tests;

/// <summary>
/// The recycle folder over the real installation: who may look and who may purge, that the answer never
/// names where the folder is, that a purge removes only what it was asked to and says so in the activity
/// log, and that the opt-in retention window does nothing at its default and does its work once set.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class RecycleHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_recycle_http";

    private string _root = null!;
    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private string _member = null!;

    private string Library => Path.Combine(_root, "library");

    private string Recycle => Path.Combine(Library, ".recycle");

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"cinomni-recycle-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Recycle);
        Put(".recycle/20200101000000-Old.mkv", 100);
        Put(".recycle/20200301000000-Older Still.mkv", 20);
        Put(".recycle/Sub/99990101000000-Not Yet.mkv", 7);
        Put("Movies/Keep (2020)/Keep (2020).mkv", 50);

        _host = await InstallationTestHost.StartAsync(
            Database,
            // The files were put there a moment ago, which is what the disk would say. Their names tell the age here.
            services => services.Replace(ServiceDescriptor.Singleton(sp => new RecycleFolder(
                sp.GetRequiredService<ImportOptions>(), TimeProvider.System, NullLogger<RecycleFolder>.Instance)
            {
                ChangedAt = _ => null,
            })),
            root: _root);
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Only_an_administrator_may_look_or_purge()
    {
        foreach (var (method, uri, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, "/api/imports/recycle", null),
            (HttpMethod.Post, "/api/imports/recycle/purge", new { olderThanDays = 0 }),
        })
        {
            using var anonymous = await _host.SendAsync(method, uri, null, body);
            using var member = await _host.SendAsync(method, uri, _member, body);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        }

        Assert.Equal(3, Directory.EnumerateFiles(Recycle, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task The_summary_and_preview_name_files_relative_to_the_folder_and_never_where_it_is()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/imports/recycle?olderThanDays=30", _admin);
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body.GetProperty("present").GetBoolean());
        Assert.Equal(3, body.GetProperty("files").GetInt32());
        Assert.Equal(127, body.GetProperty("bytes").GetInt64());
        Assert.Equal(0, body.GetProperty("retentionDays").GetInt32());

        var preview = body.GetProperty("preview");
        Assert.Equal(2, preview.GetProperty("files").GetInt32());
        Assert.Equal(
            ["20200101000000-Old.mkv", "20200301000000-Older Still.mkv"],
            preview.GetProperty("names").EnumerateArray().Select(n => n.GetProperty("name").GetString()!).Order().ToArray());
        Assert.DoesNotContain(_root, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_purge_removes_what_was_asked_audits_it_and_leaves_the_library_alone()
    {
        using var purge = await _host.SendAsync(
            HttpMethod.Post, "/api/imports/recycle/purge", _admin, new { olderThanDays = 30 });
        var result = JsonDocument.Parse(await purge.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.OK, purge.StatusCode);
        Assert.Equal(2, result.GetProperty("removed").GetInt32());
        Assert.Equal(120, result.GetProperty("removedBytes").GetInt64());
        Assert.True(File.Exists(Path.Combine(Recycle, "Sub", "99990101000000-Not Yet.mkv")));
        Assert.True(File.Exists(Path.Combine(Library, "Movies", "Keep (2020)", "Keep (2020).mkv")));

        using var log = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);
        var items = JsonDocument.Parse(await log.Content.ReadAsStringAsync()).RootElement.GetProperty("items");
        var line = Assert.Single(items.EnumerateArray(), i => i.GetProperty("action").GetString() == "storage.recycle_purged");
        Assert.NotEqual(JsonValueKind.Null, line.GetProperty("actorId").ValueKind);
        Assert.Contains("removed=2", line.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_root, line.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"olderThanDays\":-1}")]
    [InlineData("{\"olderThanDays\":99999}")]
    public async Task A_body_that_forgets_the_age_or_gets_it_wrong_removes_nothing(string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/imports/recycle/purge")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", _admin);

        using var response = await _host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(3, Directory.EnumerateFiles(Recycle, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task The_retention_window_does_nothing_by_default_and_works_once_an_administrator_sets_it()
    {
        await RunRetentionAsync();
        Assert.Equal(3, Directory.EnumerateFiles(Recycle, "*", SearchOption.AllDirectories).Count());

        using var set = await _host.SendAsync(HttpMethod.Put, "/api/operations/settings/storage.recycleRetentionDays", _admin,
            new { value = "30", expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        await RunRetentionAsync();

        var left = Assert.Single(Directory.EnumerateFiles(Recycle, "*", SearchOption.AllDirectories));
        Assert.Equal("99990101000000-Not Yet.mkv", Path.GetFileName(left));
    }

    private async Task RunRetentionAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<PurgeRecycleCommand>>();
        Assert.True((await handler.HandleAsync(new PurgeRecycleCommand())).IsSuccess);
    }

    private void Put(string relative, int bytes)
    {
        var path = Path.Combine(_root, "library", relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }
}
