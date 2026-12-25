using Cinomni.Downloads.Contracts;
using Cinomni.Host.Health;
using Cinomni.Host.Storage;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Storage;
using Cinomni.Metadata.Application;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cinomni.Host.Operations;

/// <summary>The four states a step can be in.</summary>
internal static class SetupStates
{
    public const string Done = "done";
    public const string Todo = "todo";
    public const string Skipped = "skipped";

    /// <summary>The answer could not be worked out right now. It is not a failure of the step.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>One step of the first-run checklist as the console shows it.</summary>
/// <param name="Id">Stable name of the step.</param>
/// <param name="State">One of <see cref="SetupStates"/>.</param>
/// <param name="Reason">A code that says why it is not done; <c>null</c> when it is.</param>
/// <param name="Link">The console route where the step is dealt with.</param>
/// <param name="Group"><c>core</c> for what every installation needs, <c>acquisition</c> for what finding and downloading needs.</param>
/// <param name="Skippable">Whether the operator may decide to leave it.</param>
internal sealed record SetupStepView(string Id, string State, string? Reason, string Link, string Group, bool Skippable);

/// <summary>The whole checklist.</summary>
/// <param name="PlaybackOnly">Whether the installation is playback only: the operator said so, or it was started without a download engine.</param>
/// <param name="PlaybackOnlyByConfiguration">Whether the installation itself has no download engine, so the decision cannot be undone from the console.</param>
/// <param name="Complete">Whether no step is left to do.</param>
/// <param name="Steps">The steps, in the order to do them.</param>
internal sealed record SetupView(bool PlaybackOnly, bool PlaybackOnlyByConfiguration, bool Complete, IReadOnlyList<SetupStepView> Steps);

/// <summary>
/// The first-run checklist. Whether a step is done is always worked out from what the installation
/// holds right now: nothing is stored to say "done". The only thing stored is what the operator decided
/// to skip, so a step that was skipped and then done by hand shows as done, and one that stops being true
/// shows as to do again.
/// </summary>
internal sealed class SetupChecklist(
    OperationsDbContext dbContext,
    InstallationFacts facts,
    StorageGuard storage,
    StorageSpaceSampler sampler,
    SettingsSecretCipher cipher,
    SettingsQuery settings,
    BackupAdministration backups,
    IConfiguration configuration,
    Cinomni.Downloads.Contracts.IDownloadQuery downloads,
    DownloadEngineUse engineUse,
    LibraryFolderQuery libraryFolders,
    ManagedLibraryStatus library,
    IServiceScopeFactory scopes,
    WritableProbe writable,
    IAdminAudit audit,
    IUnitOfWork unitOfWork,
    TimeProvider clock)
{
    /// <summary>The decision that skips every acquisition step at once.</summary>
    public const string PlaybackOnlyId = "playback_only";

    private const string Core = "core";
    private const string Acquisition = "acquisition";

    private static readonly SetupStepDefinition[] Definitions =
    [
        new("storage", Core, false, "/console"),
        new("secrets", Core, false, "/console/settings"),
        new("metadata", Core, true, "/console/settings"),
        new("backups", Core, true, "/console"),
        new("second_factor", Core, true, "/account"),
        new("adoption", Core, true, "/console/library"),
        new("sources", Acquisition, true, "/console/indexers"),
        new("engine", Acquisition, true, "/console"),
        new("profile", Acquisition, true, "/console/profiles"),
        new("subtitles", Acquisition, true, "/console/settings"),
    ];

    public static bool IsStep(string id) => Definitions.Any(d => d.Id == id);

    public static bool IsSkippable(string id) => Definitions.FirstOrDefault(d => d.Id == id)?.Skippable == true;

    public async Task<SetupView> ReadAsync(CancellationToken cancellationToken)
    {
        var decisions = (await dbContext.SetupDecisions.AsNoTracking().Select(d => d.Step).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var mode = DownloadEngineModes.Parse(configuration[DownloadEngineModes.ConfigurationKey]);

        // An installation started without a download engine has already said it only plays: it needs
        // no decision recorded for the acquisition steps to stop being asked for.
        var byConfiguration = mode == DownloadEngineMode.None;
        var playbackOnly = byConfiguration || decisions.Contains(PlaybackOnlyId);
        var counts = await facts.ReadAsync(cancellationToken);
        var summaries = (await settings.ListAsync(cancellationToken)).ToDictionary(s => s.Key, StringComparer.Ordinal);
        var backup = await backups.StatusAsync(cancellationToken);

        var steps = new List<SetupStepView>();
        foreach (var definition in Definitions)
        {
            var (done, reason) = await EvaluateAsync(definition.Id, counts, summaries, backup, mode, cancellationToken);
            var skipped = decisions.Contains(definition.Id)
                || (playbackOnly && definition.Group == Acquisition);

            var state = done == Outcome.Unknown ? SetupStates.Unavailable
                : done == Outcome.Done ? SetupStates.Done
                : skipped && definition.Skippable ? SetupStates.Skipped
                : SetupStates.Todo;

            steps.Add(new SetupStepView(
                definition.Id, state, state == SetupStates.Done ? null : reason, definition.Link, definition.Group, definition.Skippable));
        }

        return new SetupView(
            playbackOnly,
            byConfiguration,
            steps.All(s => s.State is SetupStates.Done or SetupStates.Skipped),
            steps);
    }

    /// <summary>Skips or un-skips a step, or the whole acquisition side. Returns false for a step that does not exist.</summary>
    public async Task<bool?> DecideAsync(string id, bool skipped, Guid? actor, CancellationToken cancellationToken)
    {
        if (id != PlaybackOnlyId && !IsStep(id))
        {
            return null;
        }

        try
        {
            // The decision and its activity-log line commit together or not at all.
            await unitOfWork.ExecuteAsync(async token =>
            {
                var existing = await dbContext.SetupDecisions.FirstOrDefaultAsync(d => d.Step == id, token);
                if (skipped && existing is null)
                {
                    dbContext.SetupDecisions.Add(new SetupDecision
                    {
                        Step = id,
                        DecidedAt = clock.GetUtcNow(),
                        DecidedBy = actor ?? Guid.Empty,
                    });
                }
                else if (!skipped && existing is not null)
                {
                    dbContext.SetupDecisions.Remove(existing);
                }
                else
                {
                    return;
                }

                await dbContext.SaveChangesAsync(token);
                await audit.RecordAsync(
                    new AdminAuditEntry(actor, skipped ? "setup.step_skipped" : "setup.step_restored", "setup_step", id),
                    token);
            }, cancellationToken);
        }
        catch (DbUpdateException failure) when (failure.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A second request for the same step got there first: the step is already skipped, which is what was asked.
            dbContext.ChangeTracker.Clear();
        }

        return true;
    }

    private enum Outcome
    {
        Todo,
        Done,
        Unknown,
    }

    private async Task<(Outcome Outcome, string? Reason)> EvaluateAsync(
        string id,
        InstallationCounts counts,
        IReadOnlyDictionary<string, SettingSummary> summaries,
        BackupStatusView backup,
        DownloadEngineMode mode,
        CancellationToken cancellationToken)
    {
        switch (id)
        {
            case "storage":
                return await StorageAsync(cancellationToken);

            case "secrets":
                return cipher.IsAvailable
                    ? (Outcome.Done, null)
                    : (Outcome.Todo, SettingsSecretCipher.SecretsUnavailableErrorCode);

            case "metadata":
                return Supplied(summaries, "metadata.tmdb.apiKey", "metadata.tvdb.apiKey")
                    ? (Outcome.Done, null)
                    : (Outcome.Todo, KeylessProviderConfigured() ? "metadata.series_only" : "metadata.no_provider");

            case "backups":
                return Backups(backup);

            case "second_factor":
                return counts.AdministratorsWithSecondFactor > 0
                    ? (Outcome.Done, null)
                    : (Outcome.Todo, "account.no_second_factor");

            case "adoption":
                return counts.LibraryAssets > 0 ? (Outcome.Done, null) : (Outcome.Todo, await EmptyLibraryReasonAsync(cancellationToken));

            case "sources":
                return counts.EnabledIndexers > 0 ? (Outcome.Done, null) : (Outcome.Todo, "discovery.no_indexer");

            case "engine":
                return await EngineAsync(mode, cancellationToken);

            case "profile":
                return counts.Profiles > 0 ? (Outcome.Done, null) : (Outcome.Todo, "decision.no_profile");

            case "subtitles":
                return Supplied(summaries, "subtitles.wantedLanguages")
                    ? (Outcome.Done, null)
                    : (Outcome.Todo, "subtitles.no_language");

            default:
                return (Outcome.Unknown, "setup.unknown_step");
        }
    }

    /// <summary>
    /// Whether backups are being taken. A set nobody has checked yet still means they are; one that failed its
    /// check or whose files are gone does not. That a backup is good, or was ever restored, is not this step's claim.
    /// </summary>
    private static (Outcome, string?) Backups(BackupStatusView backup)
    {
        if (!backup.Enabled)
        {
            return (Outcome.Todo, "backup.disabled");
        }

        return backup.Newest.State switch
        {
            BackupStates.Unchecked or BackupStates.Verified => (Outcome.Done, null),
            BackupStates.Unknown => (Outcome.Unknown, backup.Newest.ReasonCode),
            BackupStates.CheckFailed => (Outcome.Todo, BackupAdvice.CheckFailedCode),
            BackupStates.Missing => (Outcome.Todo, BackupAdvice.SetMissingCode),
            _ => (Outcome.Todo, backup.LastFailure is { RecoveredSince: false } failure ? failure.ReasonCode : "backup.none_yet"),
        };
    }

    /// <summary>TVmaze needs no key and knows only series, so without another provider films stay unidentified.</summary>
    private bool KeylessProviderConfigured() =>
        (configuration.GetSection("Metadata:Providers").Get<string[]>() ?? new MetadataOptions().Providers)
            .Contains("tvmaze", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Why there is nothing to play yet. A folder that was added and never finished is not the same as
    /// never having added one: what is left to do is a different thing in each case.
    /// </summary>
    private async Task<string> EmptyLibraryReasonAsync(CancellationToken cancellationToken)
    {
        var folders = await libraryFolders.ListRootsAsync(cancellationToken);
        if (folders.Any(f => f.LastScan is { IsActive: true }))
        {
            return "library.scanning";
        }

        return folders.Any(f => f.Counts.Keys.Any(state => state is LibraryFileState.Matched or LibraryFileState.NeedsReview))
            ? "library.awaiting_review"
            : "library.empty";
    }

    private async Task<(Outcome, string?)> StorageAsync(CancellationToken cancellationToken)
    {
        // Before the check below, which writes: a library that is somebody's adopted folder is left alone.
        if (library.Problem is { } problem)
        {
            return (Outcome.Todo, problem.Why.Code);
        }

        if (!library.IsKnown)
        {
            return (Outcome.Unknown, "storage.write_check_pending");
        }

        var verdict = storage.Check(StorageArea.Library);
        if (verdict.Reason == StorageReasons.Unreadable)
        {
            return (Outcome.Unknown, verdict.Reason);
        }

        if (!verdict.Allowed)
        {
            return (Outcome.Todo, verdict.Reason);
        }

        if (sampler.RootFor(StorageArea.Library) is { } root)
        {
            // Found out off the request path: a stale network mount can hold a write for a long time.
            switch (await writable.IsWritableAsync(root.Path, MayWriteToLibraryAsync, cancellationToken))
            {
                case false:
                    return (Outcome.Todo, "storage.not_writable");
                case null:
                    return (Outcome.Unknown, "storage.write_check_pending");
            }
        }

        return (Outcome.Done, null);
    }

    /// <summary>
    /// Asked right before the write, and not taken from the last look: the disk can have gone since, and the
    /// write would land under its mount point.
    /// </summary>
    private async Task<bool> MayWriteToLibraryAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IManagedLibrary>().FindProblemAsync() is null;
    }

    private async Task<(Outcome, string?)> EngineAsync(DownloadEngineMode mode, CancellationToken cancellationToken)
    {
        if (mode == DownloadEngineMode.None)
        {
            return (Outcome.Todo, DownloadEngineModes.NotConfiguredCode);
        }

        if (!await engineUse.IsNeededAsync(cancellationToken))
        {
            return (Outcome.Todo, DownloadEngineUse.NotUsedCode);
        }

        var tunnel = await downloads.GetTunnelStatusAsync(cancellationToken);
        if (!tunnel.Configured)
        {
            return (Outcome.Todo, "downloads.egress_not_configured");
        }

        return tunnel.Verified ? (Outcome.Done, null) : (Outcome.Todo, "downloads.egress_unverified");
    }

    private static bool Supplied(IReadOnlyDictionary<string, SettingSummary> summaries, params string[] keys) =>
        keys.Any(key => summaries.TryGetValue(key, out var summary)
            && !string.Equals(summary.Source, SettingSource.Default, StringComparison.Ordinal));

    private sealed record SetupStepDefinition(string Id, string Group, bool Skippable, string Link);
}

/// <summary>
/// Whether a folder can be written to, found out by writing a file that deletes itself when closed and
/// remembering the answer for a minute, so a status page that is polled does not write on every poll.
/// <para>
/// The write runs on its own task and no lock is held across it. A request waits a short while for it and
/// then reports that the answer is not known yet, so a mount that has gone stale parks no request threads:
/// the next poll finds the answer once the write returns.
/// </para>
/// </summary>
internal sealed class WritableProbe(TimeProvider clock)
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Dictionary<string, (bool Writable, DateTimeOffset At)> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<bool>> _running = new(StringComparer.Ordinal);

    /// <summary>How long a request waits for a write that has not returned.</summary>
    public TimeSpan WaitFor { get; init; } = TimeSpan.FromMilliseconds(750);

    /// <summary>The write itself; replaceable so a test can make it hang.</summary>
    internal Func<string, bool> Write { get; init; } = Try;

    /// <summary>Whether the folder can be written to, or <c>null</c> while the check has not returned.</summary>
    public Task<bool?> IsWritableAsync(string directory, CancellationToken cancellationToken) =>
        IsWritableAsync(directory, static () => Task.FromResult(true), cancellationToken);

    /// <param name="mayWrite">Asked before the write, on its task. When it says no, nothing is written and the answer is no.</param>
    public async Task<bool?> IsWritableAsync(string directory, Func<Task<bool>> mayWrite, CancellationToken cancellationToken)
    {
        Task<bool> probe;
        lock (_gate)
        {
            if (_answers.TryGetValue(directory, out var known) && clock.GetUtcNow() - known.At < KeepFor)
            {
                return known.Writable;
            }

            if (!_running.TryGetValue(directory, out probe!))
            {
                probe = Task.Run(() => RunAsync(directory, mayWrite), CancellationToken.None);
                _running[directory] = probe;
            }
        }

        var finished = await Task.WhenAny(probe, Task.Delay(WaitFor, cancellationToken));
        return finished == probe ? await probe : null;
    }

    private async Task<bool> RunAsync(string directory, Func<Task<bool>> mayWrite)
    {
        var writable = false;
        try
        {
            writable = await mayWrite() && Write(directory);
        }
        finally
        {
            lock (_gate)
            {
                _answers[directory] = (writable, clock.GetUtcNow());
                _running.Remove(directory);
            }
        }

        return writable;
    }

    private static bool Try(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            using var probe = new FileStream(
                Path.Combine(directory, $".cinomni-write-check-{Guid.NewGuid():N}"),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
