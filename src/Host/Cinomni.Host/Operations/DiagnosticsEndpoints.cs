using System.Diagnostics;
using System.Text.RegularExpressions;
using Cinomni.Downloads.Contracts;
using Cinomni.Host.Health;
using Cinomni.Host.Storage;
using Cinomni.Host.SystemInfo;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Diagnostics;
using Cinomni.Operations.Settings;
using Cinomni.Playback.Encoding;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cinomni.Host.Operations;

/// <summary>
/// The diagnostic report an operator attaches to a request for help. It is built from an allow-list:
/// each field below is named here and copied by name, so a new field somewhere else never reaches it by
/// accident. What it can hold is versions, states, counts, sizes in bytes, ages, setting keys with where
/// they come from, and codes. It never holds a value, a path, an address, a name, an e-mail or a title.
/// </summary>
internal static partial class DiagnosticsEndpoints
{
    /// <summary>The longest error code kept. A failed command's text is free-form and is never copied.</summary>
    private const int MaxCodeLength = 64;

    public static RouteGroupBuilder MapDiagnosticsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/diagnostics", async (
            [FromServices] ReadinessSnapshot readiness,
            [FromServices] StorageGuard guard,
            [FromServices] StorageSimulation simulation,
            [FromServices] StorageUsageService usage,
            [FromServices] BackupAdministration backups,
            [FromServices] OperationsQuery operations,
            [FromServices] SettingsQuery settings,
            [FromServices] HardwareCapabilitiesCache hardware,
            [FromServices] IDownloadQuery downloads,
            [FromServices] DownloadEngineUse engineUse,
            [FromServices] InstallationFacts facts,
            [FromServices] IConfiguration configuration,
            [FromServices] TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            var report = await readiness.ReadAsync(cancellationToken);
            var storage = StorageReport.Build(guard, simulation, usage, clock);
            var backup = await backups.StatusAsync(cancellationToken);
            var queue = await operations.GetQueueSnapshotAsync(cancellationToken);
            var failed = await operations.GetFailedCommandsAsync(FailedCommandsPaging.MaxLimit, cancellationToken);
            var jobs = await operations.GetJobsAsync(cancellationToken);
            var summaries = await settings.ListAsync(cancellationToken);
            var counts = await facts.ReadAsync(cancellationToken);
            var build = BuildInfo.Current;
            var mode = DownloadEngineModes.Parse(configuration[DownloadEngineModes.ConfigurationKey]);

            var egress = await EgressAsync(mode, downloads, engineUse, cancellationToken);
            var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();

            return Results.Ok(new
            {
                generatedAt = clock.GetUtcNow(),
                version = build.Version,
                commit = build.Commit,
                uptimeSeconds = Math.Max(0, (clock.GetUtcNow() - started).TotalSeconds),
                readiness = new
                {
                    status = report.Status.ToString(),
                    checks = report.Entries
                        .OrderBy(e => e.Key, StringComparer.Ordinal)
                        .Select(e => new { name = e.Key, status = e.Value.Status.ToString() }),
                },
                storage = new
                {
                    floorBytes = storage.FloorBytes,
                    areas = storage.Areas.Select(a => new
                    {
                        area = a.Area,
                        label = a.Label,
                        state = a.State,
                        freeBytes = a.FreeBytes,
                        totalBytes = a.TotalBytes,
                        writesPaused = a.WritesPaused,
                        logicalBytes = a.Usage?.LogicalBytes,
                        physicalBytes = a.Usage?.PhysicalBytes,
                    }),
                    recycle = new { files = storage.Recycle.Files, logicalBytes = storage.Recycle.LogicalBytes },
                    preparedCopies = new { copies = storage.PreparedCopies.Copies, bytes = storage.PreparedCopies.Bytes },
                },
                backup = new
                {
                    enabled = backup.Enabled,
                    running = backup.Running,
                    keepCount = backup.KeepCount,
                    // A number only when it was counted: an unreadable folder or journal is not "none".
                    sets = backup.SetsAvailable ? backup.Sets.Count : (int?)null,
                    verifiedSets = backup.SetsAvailable && backup.HistoryAvailable
                        ? backup.Sets.Count(s => s.Verification.State == "verified")
                        : (int?)null,
                    newestState = backup.Newest.State,
                    newestReasonCode = backup.Newest.ReasonCode is { } reason ? Code(reason) : null,
                    newestAgeSeconds = backup.Newest.AgeSeconds,
                    lastVerifiedAt = backup.LastVerified?.CheckedAt,
                    restoration = backup.Restoration,
                    lastSuccessAgeSeconds = backup.LastSuccess?.AgeSeconds,
                    lastSuccessSizeBytes = backup.LastSuccess?.SizeBytes,
                    lastFailureCode = backup.LastFailure is { } failure ? Code(failure.ReasonCode) : null,
                    lastFailureRecovered = backup.LastFailure?.RecoveredSince,
                },
                queue = new
                {
                    outboxPending = queue.OutboxPending,
                    oldestOutboxAgeSeconds = queue.OldestOutboxAge.TotalSeconds,
                },
                failedCommands = failed
                    .GroupBy(f => f.CommandType, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new
                    {
                        type = g.Key,
                        count = g.Count(),
                        errorCodes = g.Select(f => Code(f.Error)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
                    }),
                jobs = jobs.OrderBy(j => j.Name, StringComparer.Ordinal).Select(j => new
                {
                    name = j.Name,
                    enabled = j.Enabled,
                    lastRun = j.LastRun,
                }),
                settings = summaries.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new
                {
                    key = s.Key,
                    source = s.Source,
                    isSet = !string.Equals(s.Source, SettingSource.Default, StringComparison.Ordinal),
                }),
                hardware = new
                {
                    probed = hardware.Current.AvailableBackends.Count > 0,
                    backends = hardware.Current.AvailableBackends.Select(b => b.ToString()).Order(StringComparer.Ordinal),
                },
                egress,
                counts = new
                {
                    accounts = counts.Accounts,
                    disabledAccounts = counts.DisabledAccounts,
                    administrators = counts.Administrators,
                    administratorsWithSecondFactor = counts.AdministratorsWithSecondFactor,
                    indexers = counts.Indexers,
                    enabledIndexers = counts.EnabledIndexers,
                    channels = counts.Channels,
                    profiles = counts.Profiles,
                    libraryAssets = counts.LibraryAssets,
                },
            });
        });

        return group;
    }

    private static async Task<object> EgressAsync(
        DownloadEngineMode mode, IDownloadQuery downloads, DownloadEngineUse engineUse, CancellationToken cancellationToken)
    {
        if (mode == DownloadEngineMode.None)
        {
            return new { engine = "none", engineNeeded = false, tunnelConfigured = false, tunnelVerified = false, state = DownloadEngineModes.NotConfiguredCode };
        }

        var tunnel = await downloads.GetTunnelStatusAsync(cancellationToken);
        return new
        {
            engine = mode.ToString().ToLowerInvariant(),
            engineNeeded = await engineUse.IsNeededAsync(cancellationToken),
            tunnelConfigured = tunnel.Configured,
            tunnelVerified = tunnel.Verified,
            policy = tunnel.Policy.ToString(),
            heldTasks = tunnel.HeldTaskCount,
            state = Code(tunnel.Reason),
        };
    }

    /// <summary>
    /// Keeps a value only when it already is a code: lower-case words joined by dots, dashes or
    /// underscores. Anything else — a sentence, a path, an exception message — becomes
    /// <c>unclassified</c>, so what a failure said never travels, only that it failed.
    /// </summary>
    private static string Code(string? value) =>
        value is { Length: > 0 and <= MaxCodeLength } && CodeShape().IsMatch(value) ? value : "unclassified";

    [GeneratedRegex("^[a-z][a-z0-9]*([._-][a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();
}
