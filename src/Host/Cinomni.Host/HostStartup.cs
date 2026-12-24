using Cinomni.Acquisition;
using Cinomni.Catalog;
using Cinomni.Decision;
using Cinomni.Discovery;
using Cinomni.Downloads;
using Cinomni.Host.RateLimiting;
using Cinomni.Host.Security;
using Cinomni.Host.Storage;
using Cinomni.Identity;
using Cinomni.Import;
using Cinomni.Library;
using Cinomni.Metadata;
using Cinomni.Monitoring;
using Cinomni.Notifications;
using Cinomni.Operations;
using Cinomni.Playback;
using Cinomni.ReleaseParsing;
using Cinomni.Requests;
using Cinomni.Subtitles;

namespace Cinomni.Host;

/// <summary>
/// The startup sequence and the request pipeline of the installation, in the order the Host runs them.
/// They live here rather than as top-level statements in <c>Program</c> so that a second host — the
/// test-only one the browser journeys drive — runs exactly the same sequence instead of a copy that
/// drifts. Nothing in this file decides anything: each step is the call <c>Program</c> used to make.
/// </summary>
internal static class HostStartup
{
    /// <summary>
    /// Every module has registered its settings catalogue by now: a duplicate key across two modules is
    /// a composition bug and must stop the Host here, named, rather than surface as an unhandled 500 on
    /// the first PUT that happens to touch it. The master-key contract is a warning, never a failure:
    /// an installation without CINOMNI_SECRET_KEY still starts, its secret settings just become
    /// unwritable and any already stored read as unreadable.
    /// </summary>
    public static void VerifySettingsContracts(IServiceProvider services)
    {
        Cinomni.Operations.Settings.SettingsCatalogueStartup.VerifyUniqueKeys(services);

        Cinomni.Operations.Settings.SettingsSecretsStartup.ReportSecretsContract(
            services,
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Cinomni.Operations.Settings.SettingsSecretsStartup)));
    }

    /// <summary>
    /// The first part of the migrate sequence. Only the first position is load-bearing: Operations owns
    /// the command queue the other modules write into. The settings store's read path loads whatever
    /// operations.setting held at boot into the in-process cache before any module resolves an
    /// <c>ILiveOptions&lt;T&gt;</c>, so it runs right after that schema is current.
    /// </summary>
    public static async Task MigrateFoundationAsync(IServiceProvider services)
    {
        await services.MigrateOperationsAsync();
        await services.LoadSettingsAsync();
        await services.MigrateIdentityAsync();
    }

    /// <summary>
    /// The rest of the migrate sequence, then recovery before traffic: the platform first (requeue
    /// orphaned commands, upsert scheduled jobs), then the two modules whose work outlives the process.
    /// Neither module recovery can stop the installation from starting — the sidecar is a separate
    /// process and is routinely absent.
    /// </summary>
    public static async Task MigrateModulesAndRecoverAsync(IServiceProvider services)
    {
        await services.MigrateCatalogAsync();
        await services.MigrateMetadataAsync();
        await services.MigrateMonitoringAsync();
        await services.MigrateDiscoveryAsync();
        await services.MigrateReleaseParsingAsync();
        await services.MigrateDecisionAsync();
        await services.MigrateAcquisitionAsync();
        await services.MigrateDownloadsAsync();
        await services.MigrateImportAsync();
        await services.MigrateLibraryAsync();
        await services.MigratePlaybackAsync();
        await services.MigrateSubtitlesAsync();
        await services.MigrateRequestsAsync();
        await services.MigrateNotificationsAsync();

        // Before anything below, or any worker, can look for the library: whether the configured one is
        // Cinomni's to write to is settled first.
        await services.RecordLibraryAsync();

        // What recovery hands back to the engine depends on there being room for it, and nothing has measured
        // the volumes yet: the sampler is a hosted service, and those start with the server.
        await StorageStartup.TakeFirstReadingAsync(
            services, services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StorageStartup)));

        await services.RecoverOperationsAsync();
        await services.RecoverDownloadsAsync();
        await services.RecoverImportsAsync();
    }

    /// <summary>
    /// The middleware order and the HTTP surface. Forwarded headers come first, because whether
    /// X-Forwarded-For may be believed decides which client the rate limiter is counting; the security
    /// headers right after, so every response carries them; the error envelope next, so it wraps
    /// everything that can throw. The first rate limiter sits before authentication on purpose (it
    /// reads the connection address, never the principal, so a flood does not cost a session query);
    /// the account limiter sits after authorization so the second-factor routes count against the
    /// account a session belongs to.
    /// </summary>
    public static void UseCinomniPipeline(WebApplication app, IConfiguration configuration)
    {
        app.UseCinomniForwardedHeaders(
            configuration, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Cinomni.Host"));

        app.UseCinomniSecurityHeaders();

        app.UseCinomniApiErrors();

        // Before anything that writes a body worth compressing: the web client's files and the API.
        app.UseResponseCompression();

        // UseStaticFiles (not MapStaticAssets) reads wwwroot at runtime, so the bundle can be laid down
        // by a packaging step after the backend was published. WebClientFiles decides how long a
        // browser may keep each file — see it for why an upgrade depends on it.
        app.UseStaticFiles(WebClientFiles.Options());

        app.UseRateLimiter();

        app.UseAuthentication();
        app.UseAuthorization();

        app.UseCinomniAccountRateLimiter();

        // The HTTP surface lives in CinomniApi, so the authorization test enumerates what the Host really maps.
        app.MapCinomniEndpoints();
    }
}
