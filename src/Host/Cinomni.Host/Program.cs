using System.Text.Json.Serialization;
using Cinomni.Acquisition;
using Cinomni.Catalog;
using Cinomni.Decision;
using Cinomni.Discovery;
using Cinomni.Downloads;
using Cinomni.Identity;
using Cinomni.Import;
using Cinomni.Library;
using Cinomni.Metadata;
using Cinomni.Host.RateLimiting;
using Cinomni.Host.Security;
using Cinomni.Playback;
using Cinomni.Subtitles;
using Cinomni.Monitoring;
using Cinomni.Notifications;
using Cinomni.Host;
using Cinomni.Host.Health;
using Cinomni.Host.Observability;
using Cinomni.Host.Storage;
using Cinomni.Operations;
using Cinomni.ReleaseParsing;
using Cinomni.Requests;

// A `backup` verb is recognised before anything is built, and its tokens are kept out of the
// configuration command line so only real overrides reach the builder. Null means a normal start.
var backupCommand = BackupCommandLine.TryParse(args);

// Same for `identity reset-password` and `identity reset-two-factor`, the way back for a locked-out
// administrator. They run once the identity schema is current (see below).
var identityCommand = IdentityCommandLine.TryParse(args);

var builder = WebApplication.CreateBuilder(backupCommand?.HostArguments ?? identityCommand?.HostArguments ?? args);

// Telemetry first, so a startup failure is already correlated. Log correlation is always on and costs
// nothing; the OpenTelemetry providers are registered only when an OTLP endpoint is configured, so a
// default installation sends nothing anywhere. A configuration that cannot be honoured throws here,
// rather than exporting silently to nowhere.
var observability = builder.AddCinomniObservability();

var connectionString = builder.Configuration.GetConnectionString("Cinomni")
    ?? throw new InvalidOperationException("Missing connection string 'Cinomni'.");

// Enums travel as their names ("Tmdb", "Movie") on the wire, both in and out.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// A body missing a required field, and an exception no endpoint caught, answer in the error envelope.
builder.Services.AddCinomniApiErrors();

// Composition root: platform kernel first, then each module registers itself. The list lives in
// CinomniModules so the wiring tests compose this installation rather than a copy of it.
builder.Services.AddCinomniModules(builder.Configuration, connectionString);

// Readiness checks come after the modules, because each one asks a module for the root or the client it
// already bound rather than reading configuration a second time.
builder.Services.AddCinomniHealthChecks(observability);

// The throttle on the anonymous credential routes. After the modules, because its two keys join the
// same settings catalogue every module contributes to.
builder.Services.AddCinomniRateLimiting();

builder.Services.AddCinomniResponseCompression();

var app = builder.Build();

// Pure path arithmetic, so it runs in every environment: a backup root that overlaps a media root would
// put a dump full of delivery-channel URLs and password verifiers inside a tree the library serves from,
// and would point the only deleting code in the product at somebody's media.
BackupStartup.VerifyRootIsSeparate(app.Services);

// The same arithmetic for the transcode root: Playback deletes inside it on its own initiative.
TranscodeRootStartup.VerifyRootIsSeparate(app.Services);

// A `backup` verb never serves traffic, and it runs BEFORE the migrate sequence on purpose: `backup
// check` against an empty database must not create all sixteen schemas and mask the mismatch it exists
// to find. Restore is deliberately not a verb here — it needs the Host stopped (see BackupCommandLine).
if (backupCommand is not null)
{
    return await backupCommand.RunAsync(app.Services);
}

// Packaging: in a container the storage roots arrive as mounts, so a root this account cannot write must
// stop the start here rather than leave an import deferring forever. It proves writability, not that the
// volume behind the path is the one intended — an absent root is created. Production only.
//
// A violated contract is somebody's configuration, not a defect in this process, so it ends the start
// the way a command-line verb ends: the reason already logged, and an exit code that says the
// configuration is wrong. The application is disposed first so the logging providers flush that line
// before the process goes. Everything above this point still crashes as it always did — a composition or
// binding failure is a bug, and its stack trace is the answer to it.
if (await StartupChecks.VerifyRuntimeContractAsync(app) is { } contractExitCode)
{
    await app.DisposeAsync();
    return contractExitCode;
}

BackupStartup.ReportBackupContract(
    app.Services,
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BackupStartup)));

StorageStartup.ReportSimulation(
    app.Services,
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StorageStartup)));

// Same reasoning as the backup tool check above: this can only ever produce a log line, so it runs
// in every environment rather than only Production.
await StartupChecks.ReportHardwareCapabilitiesAsync(
    app.Services,
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StartupChecks)));

// Duplicate settings keys and the master-key contract; see HostStartup for why they run here.
HostStartup.VerifySettingsContracts(app.Services);

// Startup sequence: migrate every schema, then
// recover before serving traffic — the platform first (requeue orphaned commands, upsert scheduled
// jobs), then the two modules whose work outlives the process.
//
// Only the first position is load-bearing: Operations owns the command queue the other two write
// into. Downloads before Import is a stable convention and nothing more — a transfer that completes
// during recovery writes its DownloadCompleted to the outbox, and the relay that delivers it is a
// hosted service that does not start until app.Run(), so Import's pass cannot see it either way. It
// arrives through the ordinary relay once the installation is serving.
//
// Neither module recovery can stop the installation from starting. The sidecar is a separate process
// and is routinely absent, and a download left un-imported for one more start is a far better outcome
// than a backend that refuses to serve the library over it.
await HostStartup.MigrateFoundationAsync(app.Services);

// An `identity` verb needs the accounts table and the outbox, and nothing else: it ends here without
// starting the rest of the installation, so it can run beside a running one.
if (identityCommand is not null)
{
    return await identityCommand.RunAsync(app.Services, Console.In);
}

await HostStartup.MigrateModulesAndRecoverAsync(app.Services);

HostStartup.UseCinomniPipeline(app, builder.Configuration);

app.Run();

// Top-level statements: the serving path falls through to 0, and only a `backup` verb returns early
// with its own exit code.
return 0;
