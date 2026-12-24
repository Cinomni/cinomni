using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// An installation started with its library configured over a folder that was adopted: it starts, touches
/// nothing in that folder from its very first check on, and says what to do in the places an administrator
/// looks at.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class LibraryConflictHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_library_conflict_http";
    private const string Conflict = "import.library_conflict";
    private static readonly DateTime LongAgo = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private string _root = null!;
    private InstallationTestHost _host = null!;
    private string _admin = null!;

    private string Films => Path.Combine(_root, "films");

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"cinomni-library-conflict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(Films, ".recycle"));
        await File.WriteAllTextAsync(Path.Combine(Films, "Copper Sky (2011).mkv"), "a film");
        await File.WriteAllTextAsync(Path.Combine(Films, ".recycle", "20200101000000-Old.mkv"), "somebody else's bin");
        Directory.SetLastWriteTimeUtc(Path.Combine(Films, ".recycle"), LongAgo);
        Directory.SetLastWriteTimeUtc(Films, LongAgo);

        _host = await InstallationTestHost.StartAsync(Database, root: _root);
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
        await using var scope = _host.Services.CreateAsyncScope();
        var folders = scope.ServiceProvider.GetRequiredService<LibraryRootService>();
        await folders.EnsureManagedAsync();
        Assert.True((await folders.AddAsync("Films", Films, autoAdopt: false)).IsSuccess);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("films")]
    [InlineData("films/new")]
    [InlineData("")]
    public async Task The_check_of_the_storage_folders_leaves_an_adopted_one_alone(string library)
    {
        await RestartAsync(library);

        // The start goes on: the console is where this is read about and put right.
        Assert.Null(await StartupChecks.VerifyRuntimeContractAsync(_host.App));

        AssertFilmsUntouched();
    }

    [Fact]
    public async Task The_start_keeps_the_last_good_library_and_says_what_to_do_everywhere_it_is_looked_for()
    {
        await RestartAsync("films");
        await HostStartup.MigrateModulesAndRecoverAsync(_host.Services);

        var item = Assert.Single(
            (await GetAsync("/api/operations/attention")).GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("kind").GetString() == "library_conflict");
        Assert.Equal(("Error", Conflict), (item.GetProperty("severity").GetString(), item.GetProperty("code").GetString()));
        Assert.Contains("a folder of its own", item.GetProperty("cause").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_root, item.GetRawText(), StringComparison.Ordinal);

        var folders = (await GetAsync("/api/imports/library/roots")).EnumerateArray().ToList();
        var managed = Assert.Single(folders, folder => folder.GetProperty("kind").GetString() == "Managed");
        Assert.Equal(Path.Combine(_root, "library"), managed.GetProperty("path").GetString());
        Assert.Contains("\"Films\"", managed.GetProperty("problem").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(
            JsonValueKind.Null,
            Assert.Single(folders, folder => folder.GetProperty("kind").GetString() == "Adopted").GetProperty("problem").ValueKind);

        Assert.Equal(("todo", Conflict), await StorageStepAsync());
        AssertFilmsUntouched();
    }

    [Theory]
    [InlineData("GET", "/api/imports/recycle")]
    [InlineData("POST", "/api/imports/recycle/purge")]
    [InlineData("POST", "/api/imports/path-repair")]
    public async Task What_would_look_after_the_library_is_refused_with_the_reason(string method, string uri)
    {
        await RestartAsync("films");
        await HostStartup.MigrateModulesAndRecoverAsync(_host.Services);

        using var response = await _host.SendAsync(
            new HttpMethod(method), uri, _admin, method == "GET" ? null : new { olderThanDays = 0 });
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal((HttpStatusCode.Conflict, Conflict), (response.StatusCode, body.GetProperty("error").GetString()));
        Assert.DoesNotContain(_root, body.GetRawText(), StringComparison.Ordinal);
        AssertFilmsUntouched();
    }

    [Fact]
    public async Task The_setup_page_does_not_try_the_library_before_the_folders_were_compared()
    {
        await RestartAsync("films");

        Assert.Equal(("unavailable", "storage.write_check_pending"), await StorageStepAsync());

        AssertFilmsUntouched();
    }

    [Fact]
    public async Task Once_corrected_and_restarted_nothing_is_left_of_it()
    {
        await RestartAsync("films");
        await HostStartup.MigrateModulesAndRecoverAsync(_host.Services);
        await RestartAsync("another library");

        Assert.Null(await StartupChecks.VerifyRuntimeContractAsync(_host.App));
        await HostStartup.MigrateModulesAndRecoverAsync(_host.Services);

        Assert.True(Directory.Exists(Path.Combine(_root, "another library")));
        Assert.DoesNotContain(
            (await GetAsync("/api/operations/attention")).GetProperty("items").EnumerateArray(),
            entry => entry.GetProperty("kind").GetString() == "library_conflict");
        await using var scope = _host.Services.CreateAsyncScope();
        Assert.Equal(
            Path.Combine(_root, "another library"),
            await scope.ServiceProvider.GetRequiredService<ImportDbContext>().LibraryRoots
                .Where(root => root.Kind == LibraryRootKind.Managed).Select(root => root.Path).SingleAsync());
        AssertFilmsUntouched();
    }

    // -- helpers ----------------------------------------------------------------------------------

    /// <summary>Starts again over the same database and disk with <c>Import:LibraryRoot</c> naming another folder.</summary>
    private async Task RestartAsync(string library)
    {
        await _host.StopAsync();
        _host = await InstallationTestHost.StartAsync(
            Database,
            configuration: new Dictionary<string, string?> { ["Import:LibraryRoot"] = Path.Combine(_root, library) },
            root: _root,
            keepDatabase: true);
    }

    private async Task<(string? State, string? Reason)> StorageStepAsync()
    {
        var storage = Assert.Single(
            (await GetAsync("/api/operations/setup")).GetProperty("steps").EnumerateArray(),
            step => step.GetProperty("id").GetString() == "storage");
        return (storage.GetProperty("state").GetString(), storage.GetProperty("reason").GetString());
    }

    private async Task<JsonElement> GetAsync(string uri)
    {
        using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private void AssertFilmsUntouched()
    {
        Assert.Equal(LongAgo, Directory.GetLastWriteTimeUtc(Films));
        Assert.Equal(LongAgo, Directory.GetLastWriteTimeUtc(Path.Combine(Films, ".recycle")));
        Assert.Equal(
            [Path.Combine(".recycle", "20200101000000-Old.mkv"), "Copper Sky (2011).mkv"],
            Directory.EnumerateFiles(Films, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(Films, file)).Order(StringComparer.Ordinal));
    }
}
