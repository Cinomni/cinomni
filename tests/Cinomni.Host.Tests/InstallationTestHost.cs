using System.Net.Http.Headers;
using Cinomni.Acquisition;
using Cinomni.Acquisition.Persistence;
using Cinomni.Catalog;
using Cinomni.Catalog.Persistence;
using Cinomni.Decision;
using Cinomni.Decision.Persistence;
using Cinomni.Discovery;
using Cinomni.Discovery.Persistence;
using Cinomni.Downloads;
using Cinomni.Downloads.Persistence;
using Cinomni.Host.Health;
using Cinomni.Host.Observability;
using Cinomni.Host.RateLimiting;
using Cinomni.Identity;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Identity.Persistence;
using Cinomni.Import;
using Cinomni.Import.Persistence;
using Cinomni.Library;
using Cinomni.Library.Persistence;
using Cinomni.Metadata;
using Cinomni.Metadata.Persistence;
using Cinomni.Monitoring;
using Cinomni.Monitoring.Persistence;
using Cinomni.Notifications;
using Cinomni.Notifications.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Cinomni.Playback;
using Cinomni.Playback.Persistence;
using Cinomni.ReleaseParsing;
using Cinomni.ReleaseParsing.Persistence;
using Cinomni.Requests;
using Cinomni.Requests.Persistence;
using Cinomni.Subtitles;
using Cinomni.Subtitles.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Host.Tests;

/// <summary>
/// The whole installation — every module, the real HTTP surface, real authorization — on a real
/// PostgreSQL database and a temporary directory for every storage root, with no background worker
/// running. A test drives what it needs by hand (a sampler pass, a backup run), so nothing happens that
/// the test did not ask for and nothing waits for a timer.
/// <para>
/// It is the composition the Host itself builds (<c>AddCinomniModules</c>, <c>AddCinomniHealthChecks</c>,
/// <c>MapCinomniEndpoints</c>), so an endpoint that is registered but not wired, or wired to a service the
/// composition does not have, fails here rather than in production.
/// </para>
/// </summary>
internal sealed class InstallationTestHost : IAsyncDisposable
{
    public const string Password = "correct horse battery staple";

    private InstallationTestHost(WebApplication app, string root, HttpClient client)
    {
        App = app;
        Root = root;
        Client = client;
    }

    public WebApplication App { get; }

    /// <summary>The directory every storage root of this installation is inside.</summary>
    public string Root { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => App.Services;

    public string BackupRoot => Path.Combine(Root, "backups");

    public static string ConnectionStringFor(string database) =>
        $"Host=localhost;Port=5442;Database={database};Username=cinomni;Password=cinomni_dev";

    public static async Task<InstallationTestHost> StartAsync(
        string database,
        Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string?>? configuration = null,
        string? root = null,
        bool keepDatabase = false)
    {
        root ??= Path.Combine(Path.GetTempPath(), $"cinomni-install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        var settings = new Dictionary<string, string?>
        {
            ["Backup:Root"] = Path.Combine(root, "backups"),
            ["Backup:Enabled"] = "true",
            ["Import:LibraryRoot"] = Path.Combine(root, "library"),
            ["Downloads:Sidecar:StagingPath"] = Path.Combine(root, "downloads"),
            ["Playback:TranscodeRoot"] = Path.Combine(root, "transcodes"),
            ["Playback:PreparedRoot"] = Path.Combine(root, "prepared"),
        };
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var connectionString = ConnectionStringFor(database);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);

        builder.Services.AddCinomniApiErrors();
        builder.Services.AddCinomniModules(builder.Configuration, connectionString);
        builder.Services.AddCinomniHealthChecks(new ObservabilityOptions());
        builder.Services.AddCinomniRateLimiting();
        configureServices?.Invoke(builder.Services);

        // No background worker: the test is in charge of time. The web server's own hosted service is
        // registered by the host builder, not here, and is left alone by name.
        foreach (var descriptor in builder.Services
            .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Name != "GenericWebHostService")
            .ToList())
        {
            builder.Services.Remove(descriptor);
        }

        var app = builder.Build();

        if (!keepDatabase)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            await operations.Database.EnsureDeletedAsync();
        }

        await app.Services.MigrateOperationsAsync();
        await app.Services.LoadSettingsAsync();
        await app.Services.MigrateIdentityAsync();
        await app.Services.MigrateCatalogAsync();
        await app.Services.MigrateMetadataAsync();
        await app.Services.MigrateMonitoringAsync();
        await app.Services.MigrateDiscoveryAsync();
        await app.Services.MigrateReleaseParsingAsync();
        await app.Services.MigrateDecisionAsync();
        await app.Services.MigrateAcquisitionAsync();
        await app.Services.MigrateDownloadsAsync();
        await app.Services.MigrateImportAsync();
        await app.Services.MigrateLibraryAsync();
        await app.Services.MigratePlaybackAsync();
        await app.Services.MigrateSubtitlesAsync();
        await app.Services.MigrateRequestsAsync();
        await app.Services.MigrateNotificationsAsync();
        await app.Services.RecoverOperationsAsync();

        app.UseCinomniApiErrors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseCinomniAccountRateLimiter();
        app.MapCinomniEndpoints();

        await app.StartAsync();
        return new InstallationTestHost(app, root, app.GetTestClient());
    }

    /// <summary>Signs a new account in and returns its id and bearer token.</summary>
    public async Task<(Guid UserId, string Token)> SignInAsync(string username, UserRole role)
    {
        await using var scope = Services.CreateAsyncScope();
        var provisioning = scope.ServiceProvider.GetRequiredService<IUserProvisioning>();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionService>();

        var created = role == UserRole.Administrator
            ? await provisioning.CreateAdminAsync(username, Password)
            : await provisioning.CreateUserAsync(username, Password, role);
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Message : null);

        return (created.Value.Value, (await sessions.IssueAsync(created.Value)).Token);
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        return Client.SendAsync(request);
    }

    /// <summary>
    /// Stops the application and leaves its database and directories where they are, the way a restart
    /// does. Start a new host with the same database name, <c>root</c> and <c>keepDatabase: true</c> to
    /// see what survived.
    /// </summary>
    public async Task StopAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();

        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must never fail a test run.
        }
    }
}
