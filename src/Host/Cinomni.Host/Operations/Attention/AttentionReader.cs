using System.Globalization;
using Cinomni.Acquisition.Contracts;
using Cinomni.Catalog.Contracts;
using Cinomni.Discovery.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Host.Storage;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Storage;
using Cinomni.Metadata.Contracts;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Diagnostics;
using Cinomni.Operations.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Operations.Attention;

/// <summary>
/// Reads, from the modules that know, everything that needs a person right now. It decides nothing and
/// changes nothing: each module says what its own things are doing, and this only puts the ones that will
/// not get better alone in one list, most urgent first. A source that cannot be read fails the whole read —
/// an incomplete list that looks complete is worse than none, and the watch must not clear what it could not see.
/// </summary>
internal sealed class AttentionReader(
    IAcquisitionQuery goals,
    IImportQuery imports,
    IDownloadQuery downloads,
    IIndexerAdministration indexers,
    ICatalogQuery catalog,
    BackupAdministration backups,
    OperationsQuery operations,
    StorageGuard guard,
    StorageSimulation simulation,
    StorageUsageService usage,
    ManagedLibraryStatus library,
    ReservedFolderStatus reservedFolders,
    IContentRatingRegion classification,
    TimeProvider clock)
{
    /// <summary>An import that waits for its disk or mount is its own business for this long; after that a person is told.</summary>
    internal static readonly TimeSpan ImportPatience = TimeSpan.FromMinutes(30);

    /// <summary>How many works' titles one read looks up. The rest are shown without one.</summary>
    private const int TitleLookups = 50;

    public async Task<IReadOnlyList<AttentionItem>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var titles = new TitleCache(catalog);
        var items = new List<AttentionItem>();

        await AddGoalsAsync(items, titles, cancellationToken);
        await AddImportsAsync(items, titles, now, cancellationToken);
        await AddTransfersAsync(items, now, cancellationToken);
        await AddIndexersAsync(items, now, cancellationToken);
        AddStorage(items, now);
        AddLibrary(items);
        await AddBackupAsync(items, cancellationToken);
        await AddCommandsAsync(items, cancellationToken);
        AddClassificationRegion(items);

        return items
            .OrderBy(i => i.Severity == "Error" ? 0 : 1)
            .ThenBy(i => i.Since ?? DateTimeOffset.MaxValue)
            .ThenBy(i => i.Key, StringComparer.Ordinal)
            .ToList();
    }

    private async Task AddGoalsAsync(List<AttentionItem> items, TitleCache titles, CancellationToken cancellationToken)
    {
        foreach (var goal in (await goals.ListAsync(cancellationToken)).Where(g => g.State == IntentState.Exhausted))
        {
            var title = await titles.TitleAsync(goal.WorkId, cancellationToken);
            var last = goal.LastFailure;
            items.Add(new AttentionItem(
                $"goal:{goal.Id}:{Ticks(last?.At)}",
                AttentionKinds.GoalExhausted,
                "Error",
                $"Gave up on {title}",
                last is null
                    ? $"It tried {goal.AttemptCount} releases and none worked."
                    : $"{last.Reason} ({ClassWords(last.Class)})",
                last?.Code,
                last?.At,
                "Nothing, until somebody retries it. It is not searched again by itself.",
                null,
                new AttentionAction("link", "Open Activity", "/activity")));
        }
    }

    private async Task AddImportsAsync(
        List<AttentionItem> items, TitleCache titles, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var goalStates = (await goals.ListAsync(cancellationToken)).ToDictionary(g => g.Id.Value, g => g.State);
        foreach (var job in await imports.ListAsync(cancellationToken))
        {
            var goal = goalStates.TryGetValue(job.IntentId, out var state) ? state : (IntentState?)null;
            if (ImportItem(job, goal, now, await TitleIfNeededAsync(job, goal, now, titles, cancellationToken)) is { } item)
            {
                items.Add(item);
            }
        }
    }

    /// <summary>Only an import that is listed is worth looking its title up for.</summary>
    private static async Task<string> TitleIfNeededAsync(
        ImportJobSummary job, IntentState? goal, DateTimeOffset now, TitleCache titles, CancellationToken cancellationToken) =>
        ImportItem(job, goal, now, string.Empty) is null ? string.Empty : await titles.TitleAsync(job.WorkId, cancellationToken);

    /// <summary>
    /// What an import needs from a person, judged by its situation and not by what could be done with it:
    /// almost every import that is not finished can be retried or discarded. One that is moving, or waiting
    /// for a disk it will look at again by itself, is not listed until it has waited past
    /// <see cref="ImportPatience"/>, and then only as a warning. One that ended is listed only when nothing else
    /// will deal with it: a person did not discard it, its goal did not move on, and either the goal still
    /// waits for it or the cause was this installation and not the release, which the goal would simply replace.
    /// </summary>
    internal static AttentionItem? ImportItem(ImportJobSummary job, IntentState? goal, DateTimeOffset now, string title)
    {
        if (job.State == ImportJobState.Pending)
        {
            if (job.WaitingSince is not { } since || now - since < ImportPatience)
            {
                return null;
            }

            return new AttentionItem(
                $"import:{job.Id}:{Ticks(since)}",
                AttentionKinds.ImportNeedsPerson,
                "Warning",
                $"The import of {title} is waiting",
                job.Failure?.Reason ?? job.Reason ?? "It did not finish.",
                job.Failure?.Code,
                since,
                job.NextAttemptAt is { } next
                    ? $"It tries again by itself at {Stamp(next)}."
                    : "It tries again by itself.",
                job.NextAttemptAt,
                new AttentionAction("link", "See in Imports", "/console/imports"));
        }

        var ended = job.State is ImportJobState.Unmatched or ImportJobState.Rejected
            && job.Actions.Contains(ImportAction.Retry)
            && job.Failure?.Code is not (ImportReasons.Discarded or ImportReasons.GoalMovedOn)
            && goal is { } and not (IntentState.Available or IntentState.Exhausted or IntentState.Cancelled)
            && (goal == IntentState.Importing || job.Failure?.Class == Cinomni.Kernel.Failures.FailureClass.Environment);
        if (!ended)
        {
            return null;
        }

        return new AttentionItem(
            $"import:{job.Id}:{Ticks(job.UpdatedAt)}",
            AttentionKinds.ImportNeedsPerson,
            "Error",
            $"The import of {title} needs a decision",
            job.Failure?.Reason ?? job.Reason ?? "It did not finish.",
            job.Failure?.Code,
            job.UpdatedAt,
            "Nothing, until somebody retries it, chooses what its files are, or discards it.",
            null,
            new AttentionAction("link", "Decide in Imports", "/console/imports"));
    }

    private async Task AddTransfersAsync(List<AttentionItem> items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var task in await downloads.ListActiveAsync(cancellationToken))
        {
            if (task.StalledSince is not { } since)
            {
                continue;
            }

            items.Add(new AttentionItem(
                $"stalled:{task.Id}:{Ticks(since)}",
                AttentionKinds.TransferStalled,
                "Warning",
                "A download is not moving",
                $"No progress since {Stamp(since)}, after {Duration(now - since)}.",
                task.Failure?.Code,
                since,
                task.GivesUpAt is { } end
                    ? $"The goal gives up on this release at {Stamp(end)} and looks for another."
                    : "It is given up on once the stall timeout passes.",
                task.GivesUpAt,
                new AttentionAction("link", "Open Activity", "/activity")));
        }
    }

    private async Task AddIndexersAsync(List<AttentionItem> items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var indexer in await indexers.ListIndexersAsync(cancellationToken))
        {
            if (!indexer.Enabled || indexer.Health is not { Degraded: true } health)
            {
                continue;
            }

            items.Add(new AttentionItem(
                $"indexer:{indexer.Id}:{Ticks(health.LastSuccessAt)}",
                AttentionKinds.IndexerDown,
                "Warning",
                $"{indexer.Name} is not answering",
                $"{health.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture)} searches in a row failed.",
                health.LastFailureCode,
                health.LastFailureAt,
                health.NextAttemptAt is { } next && next > now
                    ? $"Searches leave it out until {Stamp(next)}, then try it again."
                    : "The next search tries it again.",
                health.NextAttemptAt,
                new AttentionAction("link", "Test the indexer", "/console/indexers")));
        }
    }

    private void AddStorage(List<AttentionItem> items, DateTimeOffset now)
    {
        var report = StorageReport.Build(guard, simulation, usage, clock);
        foreach (var area in report.Areas.Where(a => a.WritesPaused))
        {
            items.Add(new AttentionItem(
                $"storage:{area.Area}:{Ticks(area.PausedSince)}",
                AttentionKinds.StoragePaused,
                "Warning",
                $"{area.Label} is not taking writes",
                area.State == "missing"
                    ? "Its folder is not there: a disk or mount is missing."
                    : "It is below its free-space floor.",
                area.State == "missing" ? "storage.missing" : "storage.below_floor",
                area.PausedSince ?? now,
                "What it holds waits, and carries on by itself once there is room again.",
                null,
                new AttentionAction("link", "See storage", "/console")));
        }
    }

    /// <summary>
    /// Listed at once, unlike the imports that wait because of it: it does not pass by itself, and a household
    /// that downloads nothing this week would not hear of it.
    /// </summary>
    private void AddLibrary(List<AttentionItem> items)
    {
        if (library.Problem is { } problem)
        {
            items.Add(new AttentionItem(
                $"library:{Ticks(problem.Since)}",
                AttentionKinds.LibraryConflict,
                "Error",
                "The configured library cannot be used",
                problem.Why.Reason,
                problem.Why.Code,
                problem.Since,
                "Nothing is written to it. Imports wait, and go on by themselves once this is corrected.",
                null,
                new AttentionAction("link", "Open Library folders", "/console/library")));
        }

        items.AddRange(reservedFolders.Conflicts.Select(conflict => new AttentionItem(
            $"reserved-folder:{conflict.Folder.Purpose}:{Ticks(conflict.Since)}",
            AttentionKinds.LibraryConflict,
            "Error",
            $"The folder for {conflict.Folder.Purpose} cannot be used",
            $"It is, holds or lies inside the library folder \"{conflict.AdoptedName}\", where Cinomni never writes. "
                + $"Give it a folder of its own in the server's configuration and restart, or remove \"{conflict.AdoptedName}\" from the library folders.",
            StorageReasons.InLibraryFolder,
            conflict.Since,
            "Nothing new is written to it until this is corrected.",
            null,
            new AttentionAction("link", "Open Library folders", "/console/library"))));
    }

    private async Task AddBackupAsync(List<AttentionItem> items, CancellationToken cancellationToken)
    {
        var status = await backups.StatusAsync(cancellationToken);
        if (status.LastFailure is { RecoveredSince: false } failure)
        {
            items.Add(new AttentionItem(
                $"backup:{Ticks(failure.At)}",
                AttentionKinds.BackupFailing,
                "Error",
                "The last backup failed",
                failure.NextAction,
                failure.ReasonCode,
                failure.At,
                status.NextDueAt is { } due ? $"Another is tried at {Stamp(due)}." : "No other is scheduled.",
                status.NextDueAt,
                new AttentionAction("link", "See backups", "/console")));
        }

        if (NewestBackupItem(status) is { } item)
        {
            items.Add(item);
        }
    }

    /// <summary>
    /// The newest backup, when it cannot be counted on. One that nobody checked is not listed: the backup card
    /// says so, and every scheduled run would raise it again. Files that are gone are only news on an installation
    /// that keeps backups; an administrator who switched them off may have cleared the folder.
    /// </summary>
    internal static AttentionItem? NewestBackupItem(BackupStatusView status)
    {
        var newest = status.Newest;
        var (severity, title) = newest.State switch
        {
            BackupStates.CheckFailed => ("Error", "The newest backup failed its check"),
            BackupStates.Missing when status.Enabled => ("Warning", "The newest backup is not in its folder"),
            _ => (null, null),
        };
        if (severity is null || title is null)
        {
            return null;
        }

        return new AttentionItem(
            $"backup-{newest.State}:{newest.Name}:{Ticks(newest.CheckedAt)}",
            AttentionKinds.BackupFailing,
            severity,
            title,
            newest.NextAction ?? string.Empty,
            newest.ReasonCode,
            newest.CheckedAt ?? newest.CreatedAt,
            status.NextDueAt is { } due ? $"Another is taken at {Stamp(due)}." : "No other is scheduled.",
            status.NextDueAt,
            new AttentionAction("link", "See backups", "/console"));
    }

    private async Task AddCommandsAsync(List<AttentionItem> items, CancellationToken cancellationToken)
    {
        foreach (var command in await operations.GetFailedCommandsAsync(FailedCommandsPaging.MaxLimit, cancellationToken))
        {
            items.Add(new AttentionItem(
                $"command:{command.Id}:{Ticks(command.LastAttemptAt)}",
                AttentionKinds.CommandFailed,
                "Error",
                $"A background task failed: {command.CommandType}",
                $"It ran {command.Attempts.ToString(CultureInfo.InvariantCulture)} times and stopped.",
                DiagnosticsCode(command.Error),
                command.LastAttemptAt,
                "Nothing, until somebody retries it.",
                null,
                new AttentionAction("post", "Retry it", $"/api/operations/commands/{command.Id}/retry")));
        }
    }

    /// <summary>
    /// A classification region nothing can be ordered by leaves every content ceiling without effect, and nothing
    /// else would say so: the accounts still show the limit they were given.
    /// </summary>
    private void AddClassificationRegion(List<AttentionItem> items)
    {
        var region = classification.Current;
        if (!ClassificationRegion.IsUnsupported(region))
        {
            return;
        }

        items.Add(new AttentionItem(
            "classification-region",
            AttentionKinds.SettingWithoutEffect,
            "Warning",
            "Content ceilings are not applied",
            $"The classification region is {(region is { Length: 2 } ? region : "not a two-letter country code")}, and there is no list of age ratings for it. "
            + $"The regions with one are {string.Join(", ", ContentRatingScale.Regions)}.",
            "metadata.region_without_ratings",
            null,
            "Nothing, until the region is changed: in Settings, or where the environment fixes it.",
            null,
            new AttentionAction("link", "Open Settings", "/console/settings")));
    }

    /// <summary>A failed command's text is free-form and can quote what it was working on; only a code-shaped prefix is kept.</summary>
    private static string? DiagnosticsCode(string? error) =>
        error is { Length: > 0 } && error.Length <= 64 && error.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-')
            ? error
            : null;

    private static long Ticks(DateTimeOffset? at) => at?.UtcDateTime.Ticks ?? 0;

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Duration(TimeSpan span) => span.TotalHours >= 1
        ? $"{span.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours"
        : $"{Math.Max(1, (int)span.TotalMinutes).ToString(CultureInfo.InvariantCulture)} minutes";

    private static string ClassWords(Cinomni.Kernel.Failures.FailureClass failureClass) => failureClass switch
    {
        Cinomni.Kernel.Failures.FailureClass.Environment => "a problem with this installation, not the release",
        Cinomni.Kernel.Failures.FailureClass.Provider => "an indexer or provider problem",
        Cinomni.Kernel.Failures.FailureClass.Manual => "stopped by a person",
        _ => "the release was bad",
    };

    /// <summary>Works' titles for one read, each looked up once, and only so many.</summary>
    private sealed class TitleCache(ICatalogQuery catalog)
    {
        private readonly Dictionary<Guid, string> _known = [];

        public async Task<string> TitleAsync(Guid workId, CancellationToken cancellationToken)
        {
            if (_known.TryGetValue(workId, out var title))
            {
                return title;
            }

            title = "a title";
            if (workId != Guid.Empty && _known.Count < TitleLookups
                && await catalog.GetByIdAsync(new WorkId(workId), cancellationToken) is { } work)
            {
                title = work.Title;
            }

            _known[workId] = title;
            return title;
        }
    }
}
