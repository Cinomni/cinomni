using System.Net;
using System.Text.Json;
using Cinomni.Host.Health;
using Cinomni.Host.Storage;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// <c>GET /api/operations/storage</c> over the real installation: who may read it, what is in it, what is
/// not (a path), and that a walk is run on demand and answers at once.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class StorageReportHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_storage_report";

    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync(Database);
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Only_an_administrator_may_read_or_refresh_it()
    {
        foreach (var (method, uri) in new[] { (HttpMethod.Get, "/api/operations/storage"), (HttpMethod.Post, "/api/operations/storage/refresh") })
        {
            using var anonymous = await _host.SendAsync(method, uri, null);
            using var member = await _host.SendAsync(method, uri, _member);

            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        }
    }

    [Fact]
    public async Task The_report_names_every_area_by_label_and_never_by_path()
    {
        await _host.Services.GetRequiredService<StorageSpaceSampler>().RefreshAsync(DateTimeOffset.UtcNow);

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/storage", _admin);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(_host.Root, body, StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp", body, StringComparison.Ordinal);

        using var json = JsonDocument.Parse(body);
        var areas = json.RootElement.GetProperty("areas").EnumerateArray().ToList();
        Assert.Equal(["library", "staging", "transcodes", "prepared", "backups"], areas.Select(a => a.GetProperty("area").GetString()));
        Assert.All(areas, area => Assert.True(area.GetProperty("label").GetString()!.Length > 0));
    }

    [Fact]
    public async Task A_walk_adds_up_logical_and_physical_bytes_and_counts_a_hard_link_once()
    {
        var library = Path.Combine(_host.Root, "library");
        var staging = Path.Combine(_host.Root, "downloads");
        var recycle = Path.Combine(library, ".recycle");
        Directory.CreateDirectory(library);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(recycle);

        var downloaded = Path.Combine(staging, "release.mkv");
        await File.WriteAllBytesAsync(downloaded, new byte[10_000]);
        var landed = Path.Combine(library, "Film (2020).mkv");
        Assert.True(Cinomni.Import.Files.Hardlinks.TryLink(downloaded, landed, out var linkError), $"link() failed with {linkError}");
        await File.WriteAllBytesAsync(Path.Combine(library, "other.mkv"), new byte[2_000]);
        await File.WriteAllBytesAsync(Path.Combine(recycle, "20260101000000-old.mkv"), new byte[500]);

        await _host.Services.GetRequiredService<StorageSpaceSampler>().RefreshAsync(DateTimeOffset.UtcNow);
        await _host.Services.GetRequiredService<StorageUsageService>().Start(CancellationToken.None);

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/storage", _admin);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var areas = json.RootElement.GetProperty("areas").EnumerateArray()
            .ToDictionary(a => a.GetProperty("area").GetString()!, a => a.GetProperty("usage"));

        // The library holds the landed link and another file; the recycle folder is reported on its own.
        Assert.Equal(12_000, areas["library"].GetProperty("logicalBytes").GetInt64());
        Assert.Equal(12_000, areas["library"].GetProperty("physicalBytes").GetInt64());

        // Staging holds the same file under another name: its logical size is the whole 10 000, its
        // physical size is nothing, because the library already counted those bytes.
        Assert.Equal(10_000, areas["staging"].GetProperty("logicalBytes").GetInt64());
        Assert.Equal(0, areas["staging"].GetProperty("physicalBytes").GetInt64());

        var recycled = json.RootElement.GetProperty("recycle");
        Assert.True(recycled.GetProperty("present").GetBoolean());
        Assert.Equal(1, recycled.GetProperty("files").GetInt32());
        Assert.Equal(500, recycled.GetProperty("logicalBytes").GetInt64());

        var totals = json.RootElement.GetProperty("totals");
        Assert.Equal(22_500, totals.GetProperty("logicalBytes").GetInt64());
        Assert.Equal(12_500, totals.GetProperty("physicalBytes").GetInt64());
        Assert.True(json.RootElement.GetProperty("scan").GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task Asking_for_a_refresh_answers_202_at_once()
    {
        using var response = await _host.SendAsync(HttpMethod.Post, "/api/operations/storage/refresh", _admin);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task A_simulated_low_volume_shows_as_low_with_writes_paused_and_marked_simulated()
    {
        await using var host = await InstallationTestHost.StartAsync(
            "cinomni_test_storage_report_drill",
            configuration: new Dictionary<string, string?>
            {
                ["Storage:AllowSimulation"] = "true",
                ["Storage:SimulatedFreeBytes:Library"] = "1000",
            });
        var admin = (await host.SignInAsync("operator", UserRole.Administrator)).Token;
        await host.Services.GetRequiredService<StorageSpaceSampler>().RefreshAsync(DateTimeOffset.UtcNow);

        // Asking the guard is what moves it into the paused state.
        Assert.False(host.Services.GetRequiredService<IStorageGuard>().Check(StorageArea.Library).Allowed);

        using var response = await host.SendAsync(HttpMethod.Get, "/api/operations/storage", admin);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var library = json.RootElement.GetProperty("areas").EnumerateArray()
            .Single(a => a.GetProperty("area").GetString() == "library");

        Assert.Equal("Low", library.GetProperty("state").GetString());
        Assert.True(library.GetProperty("writesPaused").GetBoolean());
        Assert.True(library.GetProperty("simulated").GetBoolean());
        Assert.Equal(1000, library.GetProperty("freeBytes").GetInt64());
        Assert.True(json.RootElement.GetProperty("simulationActive").GetBoolean());
    }
}
