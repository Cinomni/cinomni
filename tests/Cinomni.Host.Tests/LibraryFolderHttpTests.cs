using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cinomni.Catalog;
using Cinomni.Catalog.Persistence;
using Cinomni.Identity;
using Cinomni.Identity.Application;
using Cinomni.Identity.Persistence;
using Cinomni.Import;
using Cinomni.Import.Api;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Library;
using Cinomni.Library.Persistence;
using Cinomni.Metadata;
using Cinomni.Metadata.Application;
using Cinomni.Metadata.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Cinomni.ReleaseParsing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cinomni.Host.Tests;

/// <summary>
/// The library folders as the console uses them: real routing, authentication and workers, a real
/// database and a real folder. What a scan concludes about each kind of file is proved elsewhere; here it
/// is that every request is understood, answers with its own status and envelope, and gets the work done.
/// No metadata provider is configured, so films are adopted by their names.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class LibraryFolderHttpTests : IAsyncLifetime
{
    private const string Library = "/api/imports/library";
    private const string Password = "correct horse battery staple";

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cinomni-library-http-");
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private string Media => Path.Combine(_directory.FullName, "media");

    public async Task InitializeAsync()
    {
        foreach (var film in new[] { "Copper Sky (2011).mkv", "Copper Sky (2011) copy.mkv", "Paper Lantern (2004).mkv", "extra/film.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Media, "films", film))!);
            await File.WriteAllTextAsync(Path.Combine(Media, "films", film), film[..6]);
        }

        Directory.CreateDirectory(Path.Combine(_directory.FullName, "library"));
        _app = await StartAsync();
        _client = _app.GetTestClient();

        await using var scope = _app.Services.CreateAsyncScope();
        var admin = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>().CreateAdminAsync("operator", Password);
        Assert.True(admin.IsSuccess, admin.Error.Message);
        var session = await scope.ServiceProvider.GetRequiredService<ISessionService>().IssueAsync(admin.Value);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _directory.Delete(recursive: true);
    }

    [Fact]
    public async Task A_folder_is_added_scanned_corrected_and_adopted_over_http()
    {
        var suggested = await GetAsync("/suggestions");
        Assert.Equal(Media, suggested.GetProperty("adoptionBase").GetString());
        var suggestion = Assert.Single(suggested.GetProperty("folders").EnumerateArray()).GetProperty("path").GetString();

        var root = await SendAsync(HttpMethod.Post, "/roots", new { name = "Old films", path = suggestion }, HttpStatusCode.Created);
        Assert.Equal(("Adopted", true, false), (Text(root, "kind"), root.GetProperty("readOnly").GetBoolean(), root.GetProperty("autoAdopt").GetBoolean()));
        var rootId = Text(root, "id");

        // Asked for with no body at all, which is how a button asks.
        var scan = await SendAsync(HttpMethod.Post, $"/roots/{rootId}/scans", null, HttpStatusCode.Accepted);
        Assert.Equal("Manual", Text(scan, "trigger"));
        var finished = await UntilAsync($"/scans/{Text(scan, "id")}", state => Text(state, "phase") == "Done");
        Assert.Equal(("Completed", 3, 3, 1), (Text(finished, "state"), Number(finished, "seen"), Number(finished, "needsReview"), Number(finished, "skipped")));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            Assert.NotNull((await scope.ServiceProvider.GetRequiredService<ImportDbContext>().LibraryScans.SingleAsync()).RequestedBy);
        }

        // Nobody confirmed what the films are, so they wait.
        var waiting = await GetAsync($"/files?rootId={rootId}&state=NeedsReview&state=Matched&limit=10");
        Assert.Equal(3, Number(waiting, "total"));
        Assert.All(waiting.GetProperty("items").EnumerateArray(), file => Assert.Equal("no_provider", Text(file, "reason")));
        var lantern = Assert.Single((await GetAsync($"/files?rootId={rootId}&q=lantern")).GetProperty("items").EnumerateArray());
        Assert.Equal(("Paper Lantern (2004).mkv", "Paper Lantern", 2004), (Text(lantern, "path"), Text(lantern, "parsedTitle"), Number(lantern, "parsedYear")));

        // One is corrected and adopted in one step. The others are adopted as they are, and one of them turns
        // out to be a copy. A file that does not exist is named.
        var assigned = await SendAsync(
            HttpMethod.Post,
            "/files/assign",
            new { fileIds = new[] { Text(lantern, "id") }, kind = "Movie", title = "Paper Lanterns", year = 2005, adopt = true },
            HttpStatusCode.Accepted);
        Assert.Equal(1, Number(assigned, "accepted"));
        var others = waiting.GetProperty("items").EnumerateArray().Select(file => Text(file, "id")).Where(id => id != Text(lantern, "id"));
        var adopted = await SendAsync(
            HttpMethod.Post, "/files/adopt", new { fileIds = others.Append(Guid.Empty.ToString()) }, HttpStatusCode.Accepted);
        Assert.Equal(2, Number(adopted, "accepted"));
        Assert.Equal("import.library_file_not_found", Text(Assert.Single(adopted.GetProperty("skipped").EnumerateArray()), "error"));

        var counts = (await UntilAsync($"/roots/{rootId}", state => Number(state.GetProperty("counts"), "adopting") == 0)).GetProperty("counts");
        Assert.Equal((2, 1), (Number(counts, "registered"), Number(counts, "duplicate")));
        lantern = Assert.Single((await GetAsync($"/files?q=lantern")).GetProperty("items").EnumerateArray());
        Assert.Equal("Paper Lanterns", Text(lantern.GetProperty("match"), "title"));
        Assert.True(lantern.GetProperty("match").GetProperty("locked").GetBoolean());

        await SendAsync(HttpMethod.Patch, $"/roots/{rootId}", new { autoAdopt = true }, HttpStatusCode.OK);
        await SendAsync(HttpMethod.Delete, $"/roots/{rootId}", null, HttpStatusCode.Accepted);
        await UntilAsync("/roots", state => state.EnumerateArray().All(known => Text(known, "id") != rootId));
        Assert.Equal(4, Directory.GetFiles(Media, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task What_a_scan_left_out_is_named_with_its_reason_and_never_with_an_absolute_path()
    {
        var films = Path.Combine(Media, "films");
        await File.WriteAllTextAsync(Path.Combine(films, "notes.txt"), "notes");
        await File.WriteAllTextAsync(Path.Combine(films, "Paper Lantern (2004)-trailer.mkv"), "a trailer");
        var root = await SendAsync(HttpMethod.Post, "/roots", new { name = "Old films", path = films }, HttpStatusCode.Created);
        var scan = await SendAsync(HttpMethod.Post, $"/roots/{Text(root, "id")}/scans", null, HttpStatusCode.Accepted);
        var finished = await UntilAsync($"/scans/{Text(scan, "id")}", state => Text(state, "phase") == "Done");

        var skipped = await GetAsync($"/scans/{Text(scan, "id")}/skipped");

        Assert.Equal((3, 3), (Number(finished, "skipped"), Number(skipped, "total")));
        Assert.True(skipped.GetProperty("complete").GetBoolean());
        Assert.Equal(
            ["ExtraFile 1 Paper Lantern (2004)-trailer.mkv", "ExtraFolder 1 extra", "NotVideo 1 notes.txt"],
            skipped.GetProperty("reasons").EnumerateArray().Select(group =>
                $"{Text(group, "reason")} {Number(group, "total")} {string.Join('|', group.GetProperty("paths").EnumerateArray().Select(path => path.GetString()))}"));
        Assert.DoesNotContain(_directory.FullName, skipped.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(
            "import.library_scan_not_found",
            await RefusalAsync(HttpMethod.Get, $"/scans/{Guid.NewGuid()}/skipped", null, HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task Whatever_cannot_be_done_says_so_with_its_own_status()
    {
        // On Windows, where only a development host runs, a path without a drive is not absolute.
        Assert.Equal(
            OperatingSystem.IsWindows() ? "import.library_path_not_absolute" : "import.library_path_system",
            await RefusalAsync(HttpMethod.Post, "/roots", new { path = "/etc" }, HttpStatusCode.BadRequest));
        Assert.Equal("import.library_path_required", await RefusalAsync(HttpMethod.Post, "/roots", new { name = "x" }, HttpStatusCode.BadRequest));
        var nobody = Guid.NewGuid();
        Assert.Equal("import.library_root_not_found", await RefusalAsync(HttpMethod.Get, $"/roots/{nobody}", null, HttpStatusCode.NotFound));
        Assert.Equal("import.library_root_not_found", await RefusalAsync(HttpMethod.Post, $"/roots/{nobody}/scans", null, HttpStatusCode.NotFound));
        Assert.Equal("import.library_scan_not_found", await RefusalAsync(HttpMethod.Post, $"/scans/{nobody}/cancel", null, HttpStatusCode.NotFound));
        Assert.Equal("import.library_files_required", await RefusalAsync(HttpMethod.Post, "/files/ignore", new { }, HttpStatusCode.BadRequest));

        var managed = Text(Assert.Single((await GetAsync("/roots")).EnumerateArray()), "id");
        Assert.Equal("import.library_root_managed", await RefusalAsync(HttpMethod.Delete, $"/roots/{managed}", null, HttpStatusCode.Conflict));

        _client.DefaultRequestHeaders.Authorization = null;
        using var anonymous = await _client.GetAsync($"{Library}/roots");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // -- requests ---------------------------------------------------------------------------------

    private Task<JsonElement> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null, HttpStatusCode.OK);

    private async Task<string> RefusalAsync(HttpMethod method, string path, object? body, HttpStatusCode expected)
    {
        var answer = await SendAsync(method, path, body, expected);
        Assert.False(string.IsNullOrWhiteSpace(Text(answer, "message")));
        return Text(answer, "error");
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, Library + path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path} answered {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    /// <summary>Asks until the background work shows in the answer, as the console does.</summary>
    private async Task<JsonElement> UntilAsync(string path, Func<JsonElement, bool> isDone)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var answer = await GetAsync(path);
            if (isDone(answer))
            {
                return answer;
            }

            Assert.True(DateTime.UtcNow < deadline, $"{path} never got there: {answer}");
            await Task.Delay(100);
        }
    }

    private static string Text(JsonElement element, string property) => element.GetProperty(property).GetString()!;

    private static int Number(JsonElement element, string property) => element.GetProperty(property).GetInt32();

    // -- host -------------------------------------------------------------------------------------

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // As Program configures it: enums cross HTTP as their names.
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        builder.Services.AddOperations("Host=localhost;Port=5442;Database=cinomni_test_library_folder_http;Username=cinomni;Password=cinomni_dev");
        builder.Services.AddIdentityModule();
        builder.Services.AddIdentityAuthentication();
        builder.Services.AddCatalogModule();
        builder.Services.AddMetadataModule();
        var metadata = new MetadataOptions { Providers = [] };
        builder.Services.AddSingleton(metadata);
        builder.Services.AddLiveOptions<MetadataOptions>(_ => metadata);
        builder.Services.AddReleaseParsingModule();
        builder.Services.AddLibraryModule();
        builder.Services.AddSingleton(new LibraryFolderOptions { AdoptionBase = Media });
        builder.Services.AddImportModule();
        builder.Services.AddSingleton(new ImportOptions { LibraryRoot = Path.Combine(_directory.FullName, "library"), MinVideoBytes = 1 });
        builder.Services.AddSingleton<IImportFileSystem, LocalImportFileSystem>();
        builder.Services.AddSingleton<IMediaProbe, AnythingIsAFilm>();
        builder.Services.WithoutMessageWorkers();
        var app = builder.Build();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            await operations.Database.EnsureDeletedAsync();
            await operations.Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<ImportDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<LibraryDbContext>().Database.MigrateAsync();
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapLibraryFolderEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class AnythingIsAFilm : IMediaProbe
    {
        public Task<MediaInfo> ProbeAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaInfo("matroska,webm", 5400, 1, [new MediaStreamInfo(0, MediaStreamKind.Video, "h264", null, 1920, 1080, null, true, false)]));
    }
}
