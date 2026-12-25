using System.Net;
using System.Text.Json.Serialization;
using Cinomni.E2E.Host;
using Cinomni.Downloads.Engine;
using Cinomni.Discovery.Indexers;
using Cinomni.Host;
using Cinomni.Host.Health;
using Cinomni.Host.Observability;
using Cinomni.Import.Files;
using Cinomni.Host.RateLimiting;
using Cinomni.Host.Updates;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

// The installation the browser journeys drive. It composes the real modules through the same two
// shared pieces the shipped Host uses (CinomniModules and HostStartup) and replaces only what lives on
// the internet: the metadata providers, the indexer, the transfer engine and the list of published
// releases. Everything else — the database, the filesystem, ffprobe, FFmpeg, playback, the workers —
// is the product.
//
// Settings arrive as environment variables, in the same Section__Key form the Host reads. The extra ones
// are named CINOMNI_E2E_*:
//   CINOMNI_E2E_WEB_ROOT   the built web client (web/dist)
//   CINOMNI_E2E_FIXTURES   the directory the generated media files are in
//   CINOMNI_E2E_STATE      where the engine keeps what it holds, so a restart finds it
//   CINOMNI_E2E_RESET      1 (default) drops the database at boot; 0 keeps it, for a restart mid-journey

var webRoot = Environment.GetEnvironmentVariable("CINOMNI_E2E_WEB_ROOT");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = string.IsNullOrWhiteSpace(webRoot) ? null : Path.GetFullPath(webRoot),
});

// The control surface answers to nothing but this machine; refusing to start on a wider binding is
// the second lock after the per-request check.
foreach (var url in (builder.Configuration["urls"] ?? "http://127.0.0.1:5290").Split(';', StringSplitOptions.RemoveEmptyEntries))
{
    var host = new Uri(url.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0")).Host;
    if (!IPAddress.TryParse(host.Trim('[', ']'), out var address) || !IPAddress.IsLoopback(address))
    {
        throw new InvalidOperationException($"The test host listens on loopback only, not on '{url}'.");
    }
}

var observability = builder.AddCinomniObservability();
var connectionString = builder.Configuration.GetConnectionString("Cinomni")
    ?? throw new InvalidOperationException("Missing connection string 'Cinomni'.");

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddCinomniApiErrors();
builder.Services.AddCinomniModules(builder.Configuration, connectionString);
builder.Services.AddCinomniHealthChecks(observability);
builder.Services.AddCinomniRateLimiting();
builder.Services.AddCinomniResponseCompression();

// The fake world. Last registration wins, so these replace what the modules registered.
var fixtures = Environment.GetEnvironmentVariable("CINOMNI_E2E_FIXTURES")
    ?? throw new InvalidOperationException("CINOMNI_E2E_FIXTURES must name the generated media directory.");
var stateFile = Environment.GetEnvironmentVariable("CINOMNI_E2E_STATE")
    ?? Path.Combine(Path.GetTempPath(), "cinomni-e2e-engine.json");

var provider = new ProviderSwitch();
var indexer = new IndexerSwitch();
var walks = new StallSwitch();
var landings = new StallSwitch();

// A fresh installation holds no torrents: what an earlier run left in the engine's state file is forgotten
// before the engine reads it, or it would answer "already have it" for a download that has no file here.
var resetting = Environment.GetEnvironmentVariable("CINOMNI_E2E_RESET") != "0";
var database = new Npgsql.NpgsqlConnectionStringBuilder(connectionString).Database;
if (resetting && database?.Contains("e2e", StringComparison.OrdinalIgnoreCase) != true)
{
    throw new InvalidOperationException($"The test host drops its database at boot, and '{database}' does not have e2e in its name.");
}

if (resetting && File.Exists(stateFile))
{
    File.Delete(stateFile);
    File.Delete(stateFile + ".hold");
}

var engine = new FixtureTorrentEngine(fixtures, stateFile);
var clock = new ShiftableClock();
var copies = new CopySwitch();

builder.Services.RemoveAll<IMetadataSource>();
builder.Services.AddSingleton<IMetadataSource>(new FakeMetadataSource("tmdb", MetadataMediaKind.Movie, provider));
builder.Services.AddSingleton<IMetadataSource>(new FakeMetadataSource("tvdb", MetadataMediaKind.Series, provider));
builder.Services.RemoveAll<IMetadataLists>();
builder.Services.AddSingleton<IMetadataLists, NoTrendingLists>();
builder.Services.RemoveAll<IIndexerClient>();
builder.Services.AddSingleton(indexer);
builder.Services.AddSingleton<IIndexerClient, FakeIndexerClient>();
builder.Services.RemoveAll<ILibraryFileReader>();
builder.Services.AddSingleton<ILibraryFileReader>(new StallingLibraryFileReader(new LocalLibraryFileReader(), walks));
builder.Services.RemoveAll<TimeProvider>();
builder.Services.AddSingleton<TimeProvider>(clock);
builder.Services.RemoveAll<IImportFileSystem>();
builder.Services.AddSingleton<IImportFileSystem>(new CopyingImportFileSystem(new LocalImportFileSystem(), copies, landings));
builder.Services.RemoveAll<ITorrentEngine>();
builder.Services.AddSingleton<ITorrentEngine>(engine);
builder.Services.RemoveAll<IReleaseFeed>();
builder.Services.AddSingleton<IReleaseFeed, FixtureReleaseFeed>();

var app = builder.Build();

if (resetting)
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
}

HostStartup.VerifySettingsContracts(app.Services);
await HostStartup.MigrateFoundationAsync(app.Services);
await HostStartup.MigrateModulesAndRecoverAsync(app.Services);
HostStartup.UseCinomniPipeline(app, builder.Configuration);
app.MapE2EControl(engine, provider, indexer, walks, clock, copies, landings);

app.Run();
