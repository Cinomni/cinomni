using System.Diagnostics;
using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Diagnostics;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Kernel.Diagnostics;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Storage;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Settings;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>
/// Drives the import job lifecycle for a completed download. Every out-of-process side effect (scan,
/// fingerprint, ffprobe, hardlink, verify) happens <b>before</b> the unit of work; the aggregate
/// change and its integration events are then written together in one transaction. The
/// whole run is idempotent and recoverable: keyed by the download task, a redelivery reuses the
/// existing job, and a file that already verified is skipped rather than re-linked (case #15).
/// <para>
/// The drive is a <b>loop over the planned files</b>, because a season pack is one download of many
/// episodes. Two publication rules follow from that and are not interchangeable:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <b>one <c>MediaAvailable</c> per landed file</b>, carrying that file's own units and numbers —
///     per-episode assets are what make per-episode subtitles, playback and resume work at all;
///   </description></item>
///   <item><description>
///     <b>exactly one <c>ImportCompleted</c> per job</b> — Acquisition's goal is per intent, so N of
///     them would drive N goal completions for a single intent.
///   </description></item>
/// </list>
/// <para>
/// A batch that loses part of itself is <b>not</b> discarded: every file that landed and verified is
/// registered and announced. Withholding the nine files a ten-file pack landed leaves them as orphans
/// inside the library tree that nothing knows about and nothing can announce later.
/// </para>
/// <para>
/// What stops a file decides what follows. A file that is not a video is the release's fault: it never
/// reaches the library, and when nothing else of the download does either, <c>ImportFailed</c> sends the
/// goal looking for another release. A disk that is full or away, or an analyser that does not run, is
/// nobody's: the job waits, says for what, and tries again by itself without telling the goal anything —
/// the goal is still being worked on.
/// </para>
/// </summary>
public sealed class ImportService(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    IImportFileSystem fileSystem,
    IMediaProbe mediaProbe,
    ImportPolicy policy,
    TargetResolution targetResolution,
    LibraryOrganizer organizer,
    ILibraryQuery library,
    ReleaseQualityReader qualityReader,
    ImportOptions options,
    ILogger<ImportService> logger,
    IAdoptedFiles adopted,
    IManagedLibrary managedLibrary,
    ImportSurroundings surroundings,
    RegisteredContent registeredContent,
    LibraryPathHolders holders,
    OperationsUnderWay underWay,
    InterruptedReplacements interrupted,
    ImportGoals goals,
    IStorageGuard storage,
    TimeProvider clock,
    ILiveOptions<MovieNamingOptions>? naming = null) : IImportProcessor
{
    /// <summary>Library paths compare the way the host filesystem does.</summary>
    private static readonly StringComparer TargetPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>The reason recorded, and sent to Acquisition, when a content path is not a folder of its own.</summary>
    internal const string ContentPathNotInStaging = "The download's content path is not a folder inside the staging area.";

    /// <summary>
    /// How many looks in a row a job gives files that are not in the staging folder before it takes them for
    /// lost: about an hour. Not at once, because a folder of a share that is coming back can already hold
    /// other things.
    /// </summary>
    internal const int MaxLooksForStagedFiles = 6;

    /// <summary>
    /// Runs one import and records how long it took and how it ended.
    /// <para>
    /// This is the longest synchronous stretch of an acquisition — scan, fingerprint, hardlink, probe —
    /// so it is the one an operator experiences as "the download finished ages ago and it is still not
    /// in the library". No path is ever recorded: a staging path is private layout and a library path
    /// spells out the title.
    /// </para>
    /// </summary>
    public async Task ProcessCompletedDownloadAsync(
        Guid downloadTaskId,
        Guid intentId,
        Guid attemptId,
        Guid workId,
        Guid targetId,
        string contentPath,
        IReadOnlyList<Guid>? unitIds = null,
        CancellationToken cancellationToken = default)
    {
        using var activity = CinomniTelemetry.Source.StartActivity("import.job", ActivityKind.Internal);
        activity?.SetTag(CinomniTelemetry.Tags.Module, CinomniTelemetry.Modules.Import);
        // The job's own id, so a trace can be tied back to a row an administrator may read. Spans only:
        // an identifier on a metric would make its cardinality unbounded.
        activity?.SetTag(CinomniTelemetry.Tags.EntityId, downloadTaskId);

        // Commands share a scope: what an earlier one failed to save must not be written with this one.
        dbContext.ChangeTracker.Clear();

        var startedAt = Stopwatch.GetTimestamp();
        string? outcome;
        try
        {
            outcome = await RunAsync(
                downloadTaskId, intentId, attemptId, workId, targetId, contentPath, unitIds, cancellationToken);
        }
        catch
        {
            // Commands share a scope. A drive that died half-way leaves its half on the tracked job, and the
            // next command's save would write it: a job that is Operating for good.
            dbContext.ChangeTracker.Clear();
            throw;
        }

        if (outcome is null)
        {
            // A redelivery that did nothing. Counting it would inflate every import figure by however
            // many times the outbox happened to retry.
            return;
        }

        activity?.SetTag(CinomniTelemetry.Tags.Outcome, outcome);
        ImportMetrics.RecordJob(outcome, Stopwatch.GetElapsedTime(startedAt));
    }

    /// <summary>
    /// The import itself. Returns the terminal outcome, or <see langword="null"/> when nothing ran
    /// because the job was already done.
    /// </summary>
    private async Task<string?> RunAsync(
        Guid downloadTaskId,
        Guid intentId,
        Guid attemptId,
        Guid workId,
        Guid targetId,
        string contentPath,
        IReadOnlyList<Guid>? unitIds,
        CancellationToken cancellationToken)
    {
        var existing = await LoadByDownloadAsync(downloadTaskId, cancellationToken);
        if (existing is not null && existing.State is not ImportJobState.Pending)
        {
            // Registered/Rejected (done) or Unmatched (waiting for a person) — a redelivered
            // DownloadCompleted must not re-drive it. Only a fresh or rolled-back-to-Pending job runs.
            return null;
        }

        var now = clock.GetUtcNow();
        var job = existing ?? await OpenJobAsync(
            downloadTaskId, intentId, attemptId, workId, targetId, contentPath, unitIds, now, cancellationToken);

        // First of all, whatever comes of this run: the title has nothing to play while its copy is set aside.
        var isPutBack = await interrupted.PutBackAsync(job, isOver: false, cancellationToken);
        var drive = new ImportDrive(job);

        // Asked before anything else, the disk included: a goal that moved on does not wait for a mount.
        if (await goals.HaveMovedOnAsync(job, cancellationToken))
        {
            job.StandDown(ImportGoals.MovedOn, now);
            return await EndAsync(drive, ImportMetrics.Outcomes.StoodDown, cancellationToken);
        }

        // Scanned only from a folder of its own inside the staging area. A content path that is the
        // staging root itself (a download whose name sanitised away to nothing) or lies outside it
        // (an edited or restored row) is refused before anything is read: scanning the root would
        // take every other download's files for this one.
        if (options.StagingRoot.Length > 0 && !PathGuard.IsStrictlyWithin(options.StagingRoot, contentPath))
        {
            logger.LogWarning(
                "Import job {JobId} was refused: its content path is not a folder inside the staging root. Nothing was scanned.",
                job.Id);
            return await LeaveUnmatchedAsync(
                drive, new Failure(ContentPathNotInStaging, Code: ImportReasons.OutsideStaging), cancellationToken);
        }

        if (await surroundings.FindObstacleAsync(contentPath, cancellationToken) is { } obstacle)
        {
            if (obstacle.Code == ImportReasons.StagedFilesGone
                && job.ReasonCode == obstacle.Code
                && job.Deferrals >= MaxLooksForStagedFiles)
            {
                return await LeaveUnmatchedAsync(drive, obstacle, cancellationToken);
            }

            job.Defer(obstacle, now);
            return await EndAsync(drive, ImportMetrics.Outcomes.Deferred, cancellationToken);
        }

        if (!isPutBack)
        {
            job.Defer(NotPutBack, now);
            return await EndAsync(drive, ImportMetrics.Outcomes.Deferred, cancellationToken);
        }

        // A re-drive of an existing job takes the scope the job recorded when it was opened, not the
        // one this call happened to carry. Startup recovery has no hand-off to echo, and resolving an
        // unconstrained scope would land the episodes a season pack ships that nobody asked for.
        unitIds ??= job.RequestedUnitIds;
        var work = await targetResolution.GetWorkAsync(job.WorkId, cancellationToken);
        var kind = work?.Kind ?? WorkKind.Movie;

        job.BeginMatching(now);

        // -- Match (specs pick the files; the fingerprints make matching by content, not name) -----
        ImportPlan plan;
        var candidates = new List<ImportFileCandidate>();
        try
        {
            plan = policy.Plan(fileSystem.EnumerateFiles(contentPath), kind, contentPath);
            foreach (var file in plan.Files)
            {
                candidates.Add(new ImportFileCandidate(
                    file.Path, file.Size, await fileSystem.ComputeFingerprintAsync(file.Path, cancellationToken)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The downloaded files of import job {JobId} could not be read.", job.Id);
            job.Defer(StagedFilesUnreadable, now);
            return await EndAsync(drive, ImportMetrics.Outcomes.Deferred, cancellationToken);
        }

        if (!plan.Accepted || candidates.Count == 0)
        {
            return await LeaveUnmatchedAsync(drive, new Failure(plan.Reason, Code: plan.Code), cancellationToken);
        }

        var matches = job.RecordMatches(candidates, now);

        // -- Decide (what each file is, whether it is a video at all, and where it will land) ------
        var landings = await PlanLandingsAsync(drive, work, kind, matches, plan.Files, unitIds, contentPath, cancellationToken);
        if (landings.Count == 0 && !job.Matches.Any(m => m.IsSettled))
        {
            if (drive.Waits.Count > 0)
            {
                job.Defer(drive.Waits[0], clock.GetUtcNow());
                return await EndAsync(drive, ImportMetrics.Outcomes.Deferred, cancellationToken);
            }

            var why = WhyNothingLanded(job);
            job.Reject(why, clock.GetUtcNow());
            drive.ReportFailure(why);
            return await EndAsync(drive, ImportMetrics.Outcomes.Rejected, cancellationToken);
        }

        // -- Operate (one recoverable operation per file that is not already in place) -------------
        job.Approve(now);
        await OperateAsync(drive, landings, cancellationToken);
        if (!job.Matches.Any(m => m.IsSettled))
        {
            job.MarkOperationFailed(drive.Waits[0], clock.GetUtcNow());
            return await EndAsync(drive, ImportMetrics.Outcomes.Deferred, cancellationToken);
        }

        // -- Register ------------------------------------------------------------------------------
        job.MarkOperated(clock.GetUtcNow());
        await AnnounceAsync(drive, downloadTaskId, cancellationToken);

        // Read from the aggregate rather than assumed: a batch that lost part of itself announces what
        // landed and returns to Pending for a re-drive, so this is not always a registration.
        return await EndAsync(
            drive,
            job.State is ImportJobState.Registered ? ImportMetrics.Outcomes.Registered : ImportMetrics.Outcomes.Deferred,
            cancellationToken);
    }

    private static readonly Failure NotPutBack = new(
        "The older copy, set aside by a run that was cut short, could not be put back in its place.",
        FailureClass.Environment,
        ImportReasons.FileOperationFailed);

    private static readonly Failure StagedFilesUnreadable = new(
        "The downloaded files could not be read.", FailureClass.Environment, ImportReasons.FileOperationFailed);

    /// <summary>Ends a job that will not land anything by itself, and tells the goal why.</summary>
    private async Task<string> LeaveUnmatchedAsync(ImportDrive drive, Failure why, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (drive.Job.State is ImportJobState.Pending)
        {
            drive.Job.BeginMatching(now);
        }

        drive.Job.MarkUnmatched(why, now);
        drive.ReportFailure(why);
        return await EndAsync(drive, ImportMetrics.Outcomes.Unmatched, cancellationToken);
    }

    /// <summary>
    /// Writes what the drive did. A job that has now waited as often as it may stops here instead, and only
    /// then does its goal hear of the failure: until then somebody was working on it.
    /// </summary>
    private async Task<string> EndAsync(ImportDrive drive, string outcome, CancellationToken cancellationToken)
    {
        var job = drive.Job;
        if (job is { IsWaiting: true, HasWaitedTooLong: true, LastFailure: { } why })
        {
            job.ExhaustRecovery(why, clock.GetUtcNow());
            drive.ReportFailure(why);
            outcome = ImportMetrics.Outcomes.Unmatched;
            logger.LogWarning(
                "Import job {JobId} waited {Deferrals} times ({Code}) and now needs an administrator.",
                job.Id, ImportJob.MaxDeferrals, why.Code);
        }
        else if (job.IsWaiting && !drive.IsRepeatOfTheLastAttempt)
        {
            logger.LogWarning(
                "Import job {JobId} is waiting ({Code}) and tries again at {NextAttemptAt}.",
                job.Id, job.ReasonCode, job.NextAttemptAt);
        }

        await PersistDriveAsync(drive, cancellationToken);
        return outcome;
    }

    /// <summary>
    /// Announces every file this drive landed as an asset. When something of the batch still has to wait,
    /// the job does <b>not</b> register: it returns to <c>Pending</c>, and a re-drive replans only the
    /// files that did not land. The ones that did are announced all the same — withholding them leaves real
    /// files inside the library tree that no module has ever heard of, and no later drive can announce them
    /// either, because they are already verified.
    /// </summary>
    private async Task AnnounceAsync(ImportDrive drive, Guid downloadTaskId, CancellationToken cancellationToken)
    {
        var job = drive.Job;
        foreach (var match in job.Matches.Where(m => m.State == ImportFileMatchState.Operated))
        {
            // Analysed before it landed. Only a row an earlier version left behind has to be read here.
            match.MarkProbed(drive.Analysed.TryGetValue(match.Seq, out var media)
                ? media
                : (await mediaProbe.InspectAsync(match.TargetPath!, cancellationToken)).Info);
        }

        if (drive.Waits.Count == 0)
        {
            AddRegistrationEvents(drive, downloadTaskId, job.Register(clock.GetUtcNow()));
            return;
        }

        AddMediaAvailableEvents(drive, downloadTaskId, job.RegisterProbedFiles());
        var first = drive.Waits[0];
        job.MarkPartiallyRegistered(
            first with { Reason = $"{drive.Waits.Count} of {job.Matches.Count} files are not in the library yet. {first.Reason}" },
            clock.GetUtcNow());
    }

    /// <summary>
    /// Decides what becomes of each file: which catalog units it serves, whether its content is already in
    /// the library, where it lands, and whether it is a video at all. A file that already landed on an
    /// earlier drive is deliberately skipped: re-planning its operation is exactly the bug that re-links a
    /// whole season pack on retry.
    /// </summary>
    private async Task<List<PlannedLanding>> PlanLandingsAsync(
        ImportDrive drive,
        WorkSummary? work,
        WorkKind kind,
        IReadOnlyList<ImportFileMatch> matches,
        IReadOnlyList<ImportFileEntry> files,
        IReadOnlyList<Guid>? unitIds,
        string contentPath,
        CancellationToken cancellationToken)
    {
        var job = drive.Job;
        var landings = new List<PlannedLanding>(matches.Count);

        // Every library path this job has already spoken for: the ones earlier drives landed, plus
        // the ones this drive plans. An episode path is composed only from catalog data, so two
        // files of one download that resolve to the same episode (a PROPER next to the original, or
        // an absolute-numbered file next to its SxxEyy twin) get an identical path — and landing
        // both silently replaces the first on disk and then fails Library's whole unit of work on
        // ux_media_versions_full_path.
        var claimed = new HashSet<string>(
            job.Matches.Where(m => m.IsSettled && m.TargetPath is not null).Select(m => m.TargetPath!),
            TargetPathComparer);

        for (var index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            var file = files[index];
            if (match.IsSettled)
            {
                logger.LogDebug("Import job {JobId} file {File} is already in the library; skipping.", job.Id, file.Path);
                continue;
            }

            var resolution = await ResolveUnitsAsync(job, kind, match, file, unitIds, contentPath, cancellationToken);
            if (!resolution.IsResolved && (kind == WorkKind.Series || match.UnitsChosenByHand))
            {
                match.MarkUnresolved(resolution.Reason!);
                continue;
            }

            match.ResolveUnits(resolution.UnitIds, resolution.SeasonNumber, resolution.EpisodeNumbers);

            if (await registeredContent.FindAsync(job, match, cancellationToken) is { } twin)
            {
                // Once per asset: a second copy of the same content in this download adds nothing.
                if (claimed.Add(twin.Path))
                {
                    match.MarkAlreadyRegistered(twin.AssetId, twin.Path);
                }
                else
                {
                    match.MarkFailed("the same content is in this download twice", ImportReasons.Rejected);
                }

                continue;
            }

            var (targetPath, refusal) = await TargetPathAsync(job, work, kind, resolution, file, cancellationToken);
            if (targetPath is null)
            {
                var reason = refusal ?? "resolved target path escapes the library root or exceeds its length limit";
                logger.LogWarning("Import job {JobId} refused a target path for {File}: {Reason}.", job.Id, file.Path, reason);
                match.MarkFailed(reason, ImportReasons.Rejected);
                continue;
            }

            if (claimed.Contains(targetPath))
            {
                var duplicate = $"another file of this download already lands at {Path.GetFileName(targetPath)}";
                logger.LogWarning("Import job {JobId} refused {File}: {Reason}.", job.Id, file.Path, duplicate);
                match.MarkFailed(duplicate, ImportReasons.Rejected);
                continue;
            }

            // Last, and before the path is taken: a damaged file must not keep its good copy out.
            if (await AnalyseAsync(drive, match, file, cancellationToken))
            {
                claimed.Add(targetPath);
                landings.Add(new PlannedLanding(match, file, targetPath));
            }
        }

        return landings;
    }

    private Task<ResolvedUnits> ResolveUnitsAsync(
        ImportJob job,
        WorkKind kind,
        ImportFileMatch match,
        ImportFileEntry file,
        IReadOnlyList<Guid>? unitIds,
        string contentPath,
        CancellationToken cancellationToken)
    {
        if (match.UnitsChosenByHand)
        {
            return targetResolution.DescribeChosenAsync(job.WorkId, kind, match, cancellationToken);
        }

        return kind == WorkKind.Series
            ? targetResolution.ResolveFileAsync(job.WorkId, file.Path, unitIds ?? [], contentPath, cancellationToken)
            : Task.FromResult(MovieUnits(job, unitIds));
    }

    /// <summary>
    /// Reads a downloaded file before it goes anywhere near the library. False when it does not land: either
    /// it is not a video, which another try would not change, or nobody could tell, which it would.
    /// </summary>
    private async Task<bool> AnalyseAsync(
        ImportDrive drive, ImportFileMatch match, ImportFileEntry file, CancellationToken cancellationToken)
    {
        var result = await mediaProbe.InspectAsync(file.Path, cancellationToken);
        switch (result.Outcome)
        {
            case MediaProbeOutcome.Unavailable:
                drive.Postpone(match, ImportReasons.ProbeUnavailable, "The media analyser (ffprobe) could not be run.");
                return false;
            case MediaProbeOutcome.TimedOut:
                drive.Postpone(match, ImportReasons.ProbeUnavailable, "Analysing the file took too long.");
                return false;
        }

        var problem = result.Outcome is not MediaProbeOutcome.Read ? "The file cannot be read as a video. It may be damaged or incomplete."
            : result.Info.Streams.All(stream => stream.Kind != MediaStreamKind.Video) ? "The file holds no video."
            : result.Info.DurationSeconds <= 0 ? "The file has no playing time."
            : null;
        if (problem is null)
        {
            drive.Analysed[match.Seq] = result.Info;
            return true;
        }

        if (!IsStillStaged(file))
        {
            // The analyser reads from a disk that can go away under it, and what it then says is not about
            // the release.
            drive.Postpone(match, ImportReasons.StagingUnavailable, "The downloaded file went away while it was being read.");
            return false;
        }

        logger.LogWarning("Import job {JobId} did not import a file: {Reason}", drive.Job.Id, problem);
        match.MarkFailed(problem, ImportReasons.UnreadableMedia);
        return false;
    }

    private bool IsStillStaged(ImportFileEntry file)
    {
        try
        {
            return fileSystem.FileExists(file.Path) && fileSystem.GetSize(file.Path) == file.Size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Where a file lands, or why it may not. Every title owns its folder — the first one under the
    /// library root — and a folder another title already has files in is not this title's to share:
    /// two works with the same title and year, most often, or two releases of the same name. Sharing it
    /// used to mean filing somebody else's film in the bin as if it were an older copy, then playing
    /// this one under that one's name. This title's files land in a folder of its own instead, tagged
    /// with its work, the same tag every time, so a re-drive and a later upgrade find it again.
    /// <para>
    /// The same goes for a name taken by a file somebody put there by hand: it is not a copy of Cinomni's
    /// to set aside, whatever title it is of, so this one lands beside it. And for one taken by a file that
    /// plays an episode this one does not hold, whatever its name says.
    /// </para>
    /// </summary>
    private async Task<(string? Path, string? Refusal)> TargetPathAsync(
        ImportJob job,
        WorkSummary? work,
        WorkKind kind,
        ResolvedUnits resolution,
        ImportFileEntry file,
        CancellationToken cancellationToken)
    {
        var plain = Compose(ownerTag: null);
        if (plain is null)
        {
            return (null, null);
        }

        if (await WhyTakenAsync(plain) is not { } taken)
        {
            return (plain, null);
        }

        foreach (var tag in LibraryOrganizer.OwnerTags(OwnerOf(job)))
        {
            if (Compose(tag) is { } tagged && await WhyTakenAsync(tagged) is null)
            {
                logger.LogInformation(
                    "Import job {JobId} lands a file under a name of its own, because {Reason}.", job.Id, taken);
                return (tagged, null);
            }
        }

        return (null, taken);

        async Task<string?> WhyTakenAsync(string path) =>
            await adopted.IsProtectedAsync(path, cancellationToken)
                ? "a file that Cinomni did not put there already has its library path"
            : await FolderHeldByAnotherWorkAsync(path, job, cancellationToken)
                ? "its library folder already belongs to another title"
            : await holders.IsHeldForSomethingElseAsync(path, job.WorkId, resolution.UnitIds, cancellationToken)
                ? "a file that plays something else already has its library path"
            : null;

        string? Compose(string? ownerTag) => kind == WorkKind.Series
            ? organizer.BuildEpisodePath(NamingOf(work!, resolution), file.Path, ownerTag)
            : organizer.BuildMoviePath(
                file.Path, naming?.Current.Format ?? MovieNamingFormat.ReleaseName, work?.Title, work?.Year, ownerTag);
    }

    /// <summary>
    /// The identity a job's files are owned by: its work, or — for a job correlated to no work, which
    /// cannot share anything with anybody — the job itself.
    /// </summary>
    private static Guid OwnerOf(ImportJob job) => job.WorkId == Guid.Empty ? job.Id : job.WorkId;

    /// <summary>
    /// Whether another title has anything in the folder <paramref name="libraryPath"/> would land in.
    /// Import's own record of what it landed is asked first: it is written by the drive that landed the
    /// file, before the next import starts, whereas Library only hears of a file once the event has been
    /// relayed and its command run — and two downloads finishing together must not both see an empty
    /// folder. Library is asked too, for what only it knows: a file a path repair has since moved.
    /// </summary>
    private async Task<bool> FolderHeldByAnotherWorkAsync(string libraryPath, ImportJob job, CancellationToken cancellationToken)
    {
        if (organizer.OwnerFolderOf(libraryPath) is not { } folder)
        {
            return false;
        }

        var prefix = folder + Path.DirectorySeparatorChar;
        var owner = OwnerOf(job);
        var landedHere = await dbContext.Matches
            .AsNoTracking()
            .Where(m => m.TargetPath != null && m.TargetPath.StartsWith(prefix)
                && (m.State == ImportFileMatchState.Operated
                    || m.State == ImportFileMatchState.Probed
                    || m.State == ImportFileMatchState.Registered))
            .Join(dbContext.Jobs, m => m.ImportJobId, j => j.Id, (m, j) => new { j.Id, j.WorkId })
            .Select(j => j.WorkId == Guid.Empty ? j.Id : j.WorkId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (landedHere.Any(other => other != owner))
        {
            return true;
        }

        var registered = await library.FindActiveWorksUnderAsync(folder, cancellationToken);
        return registered.Any(other => other != owner);
    }

    /// <summary>
    /// Whether the file at exactly <paramref name="path"/> is another title's: the latest landing Import
    /// recorded there, or the active asset Library has there.
    /// </summary>
    private async Task<bool> FileHeldByAnotherWorkAsync(string path, ImportJob job, CancellationToken cancellationToken)
    {
        var owner = OwnerOf(job);
        var landed = await dbContext.Matches
            .AsNoTracking()
            .Where(m => m.TargetPath == path
                && (m.State == ImportFileMatchState.Operated
                    || m.State == ImportFileMatchState.Probed
                    || m.State == ImportFileMatchState.Registered))
            .Join(dbContext.Jobs, m => m.ImportJobId, j => j.Id, (m, j) => new { j.Id, j.WorkId, j.CreatedAt })
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => j.WorkId == Guid.Empty ? j.Id : j.WorkId)
            .FirstOrDefaultAsync(cancellationToken);
        if (landed != Guid.Empty && landed != owner)
        {
            return true;
        }

        return await library.FindActiveByPathAsync(path, cancellationToken) is { } occupant && occupant.WorkId != owner;
    }

    /// <summary>
    /// Moves whatever already sits at a landing's target path into the recycle folder, as a recorded,
    /// recoverable operation of its own. The path is clear afterwards when the answer says so — including
    /// the ordinary case of there having been nothing there at all, which sets nothing aside.
    /// <para>
    /// A file an earlier run of this very landing put there is left alone: recycling it would file a perfectly
    /// good import in the bin — on top of the copy it replaced, which is how a relaunched import used to
    /// destroy the household's previous file. One that nothing proves to be Cinomni's, one another title owns
    /// and one that also plays something this landing does not hold are never recycled either: none of them is
    /// an older copy of this one.
    /// </para>
    /// </summary>
    private async Task<ClearedPath> TryRecycleExistingAsync(
        ImportDrive drive,
        PlannedLanding landing,
        CancellationToken cancellationToken)
    {
        var job = drive.Job;
        var target = landing.TargetPath;
        FileGlance judged;
        FileContent existing;
        string? recyclePath;
        DateTimeOffset now;
        try
        {
            // What is judged has to be what is moved. Somebody may put another file there in between.
            if (fileSystem.Glance(target) is not { } there)
            {
                return ClearedPath.Free;
            }

            judged = there;

            if (await WhyNotOursToReplaceAsync(job, landing, cancellationToken) is { } reason)
            {
                logger.LogWarning("Import job {JobId} refused to replace the file at its library path: {Reason}.", job.Id, reason);
                return ClearedPath.Taken;
            }

            // An earlier run landed it and was interrupted before its row was written. It is the same file or
            // the same bytes as the source, compared whole: a matching size and beginning is not proof.
            if (await fileSystem.HasSameContentAsync(landing.File.Path, target, cancellationToken))
            {
                return ClearedPath.LandedBefore;
            }

            if (await FileHeldByAnotherWorkAsync(target, job, cancellationToken))
            {
                logger.LogWarning("Import job {JobId} refused to replace a file that belongs to another title.", job.Id);
                return ClearedPath.Taken;
            }

            if (await fileSystem.ReadContentAsync(target, cancellationToken) is not { } content || fileSystem.Glance(target) != judged)
            {
                logger.LogWarning("Import job {JobId}: the file at its library path changed while it was being looked at.", job.Id);
                return ClearedPath.Taken;
            }

            // Stamped with the moment it goes there, not with when the import was opened: that may be weeks
            // ago, and the file would have outlived the recycle folder before it got into it.
            existing = content;
            now = Later(clock.GetUtcNow(), job.CreatedAt);
            recyclePath = organizer.FreeRecyclePath(target, now, fileSystem.FileExists);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file there could not be read: refuse this one landing rather than guess, and let the
            // rest of the download go on.
            logger.LogWarning(ex, "Import job {JobId} could not inspect the file at its library path.", job.Id);
            return ClearedPath.Taken;
        }

        if (recyclePath is null)
        {
            logger.LogWarning(
                "Import job {JobId} could not compose a recycle path for {Target}; refusing to overwrite it.", job.Id, target);
            return ClearedPath.Taken;
        }

        await underWay.BeginAsync(job.Id, FileOperationType.Recycle, target, recyclePath, existing, now, cancellationToken);
        var operation = job.PlanSettingAside(target, recyclePath, existing, now);
        try
        {
            operation.MarkExecuting();
            if (fileSystem.Glance(target) != judged)
            {
                logger.LogWarning("Import job {JobId}: the file at its library path was replaced just before it was set aside.", job.Id);
                operation.MarkFailed();
                return ClearedPath.Taken;
            }

            await fileSystem.MoveAsync(target, recyclePath, cancellationToken);
            if (fileSystem.FileExists(target))
            {
                operation.MarkFailed();
                return ClearedPath.Taken;
            }

            operation.MarkVerified();
            drive.Finished.Add(recyclePath);
            return new ClearedPath(IsClear: true, SetAside: operation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Refuse rather than let the landing delete it: a file the household owns is not something
            // to lose because the bin was unwritable.
            logger.LogWarning(ex, "Import job {JobId} could not recycle {Target}.", job.Id, target);
            operation.MarkFailed();
            return ClearedPath.Taken;
        }
    }

    /// <summary>
    /// Why the file where <paramref name="landing"/> goes is not one to take for an earlier landing or an older
    /// copy, or null when it is Cinomni's and of the same thing. Asked again although the path was free of such
    /// a file when it was chosen: analysing the download took a while, and somebody can have put a file there,
    /// or have said that the one there is another episode.
    /// </summary>
    private async Task<string?> WhyNotOursToReplaceAsync(ImportJob job, PlannedLanding landing, CancellationToken cancellationToken) =>
        await adopted.IsProtectedAsync(landing.TargetPath, cancellationToken)
            ? "nothing on record proves that Cinomni put it there"
        : await holders.IsHeldForSomethingElseAsync(landing.TargetPath, job.WorkId, landing.Match.UnitIds, cancellationToken)
            ? "something else is played from it"
        : null;

    private static DateTimeOffset Later(DateTimeOffset one, DateTimeOffset other) => one > other ? one : other;

    /// <summary>
    /// The files an earlier run of this job set aside and was cut short before it could write that down, by the
    /// path they were at. They are written down now, with the time they were moved: the household reads there
    /// where its older copy went, and one whose replacement still does not land is put back.
    /// </summary>
    private async Task<Dictionary<string, FileOperation>> RecoverSetAsideAsync(ImportDrive drive, CancellationToken cancellationToken)
    {
        var recovered = new Dictionary<string, FileOperation>(TargetPathComparer);
        foreach (var earlier in await underWay.ListAsync(drive.Job.Id, cancellationToken))
        {
            if (earlier.Type is not FileOperationType.Recycle)
            {
                continue;
            }

            drive.Finished.Add(earlier.ToPath);
            var (from, to) = interrupted.PlaceOf(earlier);
            if (fileSystem.FileExists(to) && !drive.Job.Operations.Any(operation => operation.ToPath == to))
            {
                recovered[from] = drive.Job.RecordSetAside(
                    from,
                    to,
                    new FileContent(earlier.Fingerprint, earlier.ContentWrittenAt),
                    earlier.StartedAt);
            }
        }

        return recovered;
    }

    /// <summary>
    /// Runs every planned operation. One that fails leaves its file waiting: the release is fine, what is
    /// wrong is a disk or a permission. What is about to be done to a file is written down before it is done
    /// (<see cref="OperationsUnderWay"/>): this run's own record is saved at its end, and a run that is cut
    /// short would leave files in the library that nothing says are Cinomni's.
    /// </summary>
    private async Task OperateAsync(
        ImportDrive drive,
        IReadOnlyList<PlannedLanding> landings,
        CancellationToken cancellationToken)
    {
        var job = drive.Job;
        var copied = false;
        var unidentified = false;
        var setAsideBefore = await RecoverSetAsideAsync(drive, cancellationToken);
        foreach (var landing in landings)
        {
            // Asked again for each file: analysing them took a while, and a folder may have been adopted since.
            if (await managedLibrary.FindProblemAsync(cancellationToken) is { } problem)
            {
                drive.Postpone(landing.Match, problem.Code!, problem.Reason);
                continue;
            }

            // Trash before replace. An episode's library path is derived from its numbering, so an
            // upgrade lands on exactly the path the copy being replaced occupies — and the landing
            // itself would delete it to make room. Setting it aside first is what makes the previous
            // copy recoverable; doing it after would be doing it to a file that no longer exists.
            var path = await TryRecycleExistingAsync(drive, landing, cancellationToken);
            if (!path.IsClear)
            {
                drive.Postpone(landing.Match, ImportReasons.FileOperationFailed, "The file already in its place could not be set aside.");
                continue;
            }

            var setAside = path.SetAside ?? setAsideBefore.GetValueOrDefault(landing.TargetPath);

            // Planned as the intent; the adapter reports what it managed to do and the operation is
            // corrected to that before anything is persisted.
            var operation = job.PlanOperation(landing.Match, FileOperationType.Hardlink, landing.TargetPath);
            var (failure, writtenAt) = await TryOperateAsync(drive, operation, landing, path.IsLanded, cancellationToken);
            copied |= operation.Type is FileOperationType.Copy;
            // Only for a file that stayed: a landing that failed to verify was rolled back, so there is
            // no file in the library whose provenance the report would be about.
            unidentified |= failure is null && operation.Type is FileOperationType.Unknown;

            if (failure is null)
            {
                landing.Match.MarkOperated(landing.TargetPath, writtenAt);
                drive.Finished.Add(landing.TargetPath);
                continue;
            }

            if (setAside is not null)
            {
                await PutBackAsync(job, setAside, landing.TargetPath, cancellationToken);
            }

            drive.Postpone(landing.Match, failure.Code!, failure.Reason);
        }

        KeepWhatIsToGoBack(drive);
        if (copied)
        {
            WarnFilesWereCopied(job);
        }

        if (unidentified)
        {
            WarnLandingCouldNotBeIdentified(job);
        }
    }

    /// <summary>
    /// A copy whose place is still free was set aside for nothing and could not be put back. It stays written
    /// down as under way, so that <see cref="InterruptedReplacements"/> tries again.
    /// </summary>
    private void KeepWhatIsToGoBack(ImportDrive drive) =>
        drive.Finished.ExceptWith(drive.Job.Operations
            .Skip(drive.OperationsBefore)
            .Where(operation => operation is { Type: FileOperationType.Recycle, Verified: true } && !fileSystem.FileExists(operation.FromPath))
            .Select(operation => operation.ToPath));

    /// <summary>
    /// Returns a copy that was set aside to its place, because its replacement did not land. The import may
    /// now wait for days, and the title has to keep playing meanwhile.
    /// </summary>
    private async Task PutBackAsync(
        ImportJob job, FileOperation setAside, string libraryPath, CancellationToken cancellationToken)
    {
        try
        {
            await fileSystem.MoveAsync(setAside.ToPath, libraryPath, cancellationToken);
            if (fileSystem.FileExists(libraryPath))
            {
                setAside.MarkRolledBack();
                return;
            }

            // A move of what is not there does nothing: the disk went away in the middle of the landing.
            logger.LogError(
                "Import job {JobId} could not put back the copy it had set aside: the library is not there.", job.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(
                ex, "Import job {JobId} could not put back the copy it had set aside; it is in the recycle folder.", job.Id);
        }
    }

    /// <summary>
    /// Says once, per job, that the library got a copy rather than a hardlink. Once and not per file: a
    /// season pack would otherwise repeat one installation-wide fact ten times over. The two
    /// configuration keys are named because they are what an operator has to change; no path is logged,
    /// because a staging path is private layout and a library path spells out the title.
    /// </summary>
    private void WarnFilesWereCopied(ImportJob job) =>
        logger.LogWarning(
            "Import job {JobId} copied at least one file into the library instead of hardlinking it, so "
            + "the library now holds a second full copy of bytes the download is still seeding. The "
            + "download staging root (configuration 'Downloads:Sidecar:StagingPath') and the library root "
            + "(configuration 'Import:LibraryRoot') have to be one filesystem, reachable by the account "
            + "this process runs as; on this installation they are not.",
            job.Id);

    /// <summary>
    /// Says once, per job, that a file was found already in place and the platform would not say what put
    /// it there. Only a resumed job reaches this: an earlier attempt landed the file and was interrupted
    /// before it wrote its row, so the operation type is read back off the two files themselves — and the
    /// filesystem is entitled to refuse that identity.
    /// <para>
    /// It is a warning rather than a note because the persisted <c>Unknown</c> is otherwise one row of one
    /// job that nothing surfaces, and the question it leaves open is one an operator has to answer before
    /// removing a download: whether that frees the space or destroys the household's only copy. The two
    /// paths are left out for the same reason the copy report leaves them out.
    /// </para>
    /// </summary>
    private void WarnLandingCouldNotBeIdentified(ImportJob job) =>
        logger.LogWarning(
            "Import job {JobId} found at least one file already in the library from an earlier attempt "
            + "that was interrupted before it could record what it did, and this filesystem would not say "
            + "whether that file shares its bytes with the download or is a second copy of them. The "
            + "operation is recorded as Unknown rather than guessed: nothing was re-linked and nothing "
            + "was overwritten, but whether removing the download frees that space or leaves the library "
            + "holding the only copy is not something this installation can answer for those files.",
            job.Id);

    /// <summary>
    /// One <c>MediaAvailable</c> per file <paramref name="announced"/> by this drive, then exactly
    /// one <c>ImportCompleted</c> for the whole job. A file whose content was already in the library counts
    /// for the goal and is not announced: whoever registered it did that.
    /// </summary>
    private void AddRegistrationEvents(
        ImportDrive drive, Guid downloadTaskId, IReadOnlyList<ImportFileMatch> announced)
    {
        AddMediaAvailableEvents(drive, downloadTaskId, announced);

        var job = drive.Job;
        if (job.AssetId is not { } assetId)
        {
            // Unreachable through the drive above (a job only registers once at least one file is in the
            // library), but a silent no-event import is the worst possible failure mode here.
            logger.LogError("Import job {JobId} registered with no file; no ImportCompleted was published.", job.Id);
            return;
        }

        var allUnits = job.Matches.Where(m => m.IsSettled).SelectMany(m => m.UnitIds).Distinct().ToList();
        drive.Events.Add(new ImportCompleted(job.Id, job.IntentId, job.AttemptId, assetId, Nullable(allUnits)));
    }

    /// <summary>
    /// One <c>MediaAvailable</c> per file this drive registered — never for one an earlier drive
    /// already announced, since the outbox is at-least-once and would deliver it twice.
    /// </summary>
    private void AddMediaAvailableEvents(
        ImportDrive drive, Guid downloadTaskId, IReadOnlyList<ImportFileMatch> announced)
    {
        var job = drive.Job;
        IReadOnlyList<Guid> targetIds = job.TargetId == Guid.Empty ? [] : [job.TargetId];
        foreach (var match in announced)
        {
            drive.Events.Add(new MediaAvailable(
                match.AssetId,
                job.WorkId,
                targetIds,
                job.Id,
                downloadTaskId,
                match.TargetPath!,
                match.Size,
                match.MediaInfo ?? MediaInfo.Empty,
                UnitIds: Nullable(match.UnitIds),
                SeasonNumber: match.SeasonNumber,
                EpisodeNumbers: Nullable(match.EpisodeNumbers),
                // Read from the source name, which only exists at this point: the file has already been
                // organised, and a series episode's target name no longer says where it came from.
                Quality: qualityReader.Read(match.SourcePath, job.SourcePath),
                LandedAt: match.LandedAt));
        }
    }

    /// <summary>
    /// The catalog units a movie's landed content serves. The acquisition chain supplies them; when it
    /// does not (an in-flight 1.x row, or a manual import) the job's work id is the unit, which is
    /// exactly the movie case.
    /// </summary>
    private static ResolvedUnits MovieUnits(ImportJob job, IReadOnlyList<Guid>? unitIds)
    {
        if (unitIds is { Count: > 0 })
        {
            return new ResolvedUnits(unitIds, null, [], null, null);
        }

        return job.WorkId == Guid.Empty ? ResolvedUnits.None("no work correlation") : ResolvedUnits.Work(job.WorkId);
    }

    private static EpisodeNaming NamingOf(WorkSummary work, ResolvedUnits resolution) => new(
        work.Title,
        work.Year,
        resolution.SeasonNumber ?? EpisodeFileParser.SpecialsSeasonNumber,
        resolution.EpisodeNumbers,
        resolution.EpisodeTitle);

    /// <summary>Keeps an empty collection off the wire, so a pre-series consumer sees the shape it knows.</summary>
    private static IReadOnlyList<T>? Nullable<T>(IReadOnlyList<T> values) => values.Count == 0 ? null : values;

    /// <summary>
    /// The one reason a goal is given when every file was turned down. A file that is no video says more
    /// about the release than one that is not what was asked for.
    /// </summary>
    private static Failure WhyNothingLanded(ImportJob job)
    {
        var refused = job.Matches.Where(m => !string.IsNullOrEmpty(m.Reason)).OrderBy(m => m.Seq).ToList();
        var telling = refused.FirstOrDefault(m => m.ReasonCode == ImportReasons.UnreadableMedia) ?? refused.FirstOrDefault();
        return new Failure(
            telling?.Reason ?? "no file resolved to a landable target",
            Code: telling?.ReasonCode ?? ImportReasons.NothingMatched);
    }

    private async Task<ImportJob> OpenJobAsync(
        Guid downloadTaskId,
        Guid intentId,
        Guid attemptId,
        Guid workId,
        Guid targetId,
        string contentPath,
        IReadOnlyList<Guid>? unitIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var job = ImportJob.Create(
            downloadTaskId, intentId, attemptId, workId, targetId, contentPath, now, unitIds);
        await unitOfWork.ExecuteAsync(async token =>
        {
            dbContext.Jobs.Add(job); // new root → cascade inserts the genesis history line
            await dbContext.SaveChangesAsync(token);
            await eventBus.PublishAsync(new ImportRequested(job.Id, downloadTaskId), token);
        }, cancellationToken);
        return job;
    }

    /// <summary>
    /// Runs the planned operation against the filesystem and verifies it landed intact. No failure when it did,
    /// and when the content that is now in the library had been written. On any recoverable I/O failure what
    /// this operation itself left behind is removed, the operation is marked so the trail explains what
    /// happened, and the answer is what the file now waits for.
    /// </summary>
    /// <param name="isLanded">
    /// The file is there already, by an earlier run of this landing. A failure must leave it then, and when it
    /// is not, a file that is there all the same appeared since the path was looked at and is somebody's.
    /// </param>
    private async Task<(Failure? Failure, DateTimeOffset? WrittenAt)> TryOperateAsync(
        ImportDrive drive,
        FileOperation operation,
        PlannedLanding landing,
        bool isLanded,
        CancellationToken cancellationToken)
    {
        var (match, source, targetPath) = landing;

        // Not written down is not done: without it nobody could tell the file apart from the household's if
        // this run were cut short.
        if (await ReadSourceAsync(match, source, cancellationToken) is not { } content)
        {
            operation.MarkFailed();
            return (NotLanded, null);
        }

        await underWay.BeginAsync(
            drive.Job.Id, FileOperationType.Hardlink, source.Path, targetPath, content, clock.GetUtcNow(), cancellationToken);

        var isPerformed = false;
        try
        {
            operation.MarkExecuting();
            var directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(directory))
            {
                await fileSystem.EnsureDirectoryAsync(directory, cancellationToken);
            }

            // Recorded from the outcome, not from the plan: HardlinkOrCopyAsync falls back to a copy when
            // the platform refuses the link, and the trail has to say which of the two happened. The guard
            // answers from a reading taken a while ago, so it is asked for everything copied since as well.
            operation.RecordPerformed(await fileSystem.HardlinkOrCopyAsync(
                source.Path,
                targetPath,
                bytes => storage.Check(StorageArea.Library, drive.CopiedBytes + bytes).Allowed,
                mustBeNew: !isLanded,
                cancellationToken));
            isPerformed = true;
            if (operation.Type is FileOperationType.Copy)
            {
                drive.CopiedBytes += source.Size;
            }

            if (fileSystem.Glance(targetPath) is { } landed && landed.Size == source.Size)
            {
                operation.MarkVerified();
                return (null, landed.WrittenAt);
            }

            await RollbackAsync(drive, operation, source.Path, targetPath, isLanded, cancellationToken);
            return (NotLanded, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to remove: a link or a copy that fails leaves nothing under this name, so whatever is
            // there now was put there by somebody else.
            logger.LogWarning(ex, "Import file operation failed for {Target}.", targetPath);
            operation.MarkFailed();
            operation.MarkRolledBack();
            if (!isLanded && !isPerformed)
            {
                drive.Finished.Add(targetPath);
            }

            return (ex is IOException io && LibraryFullException.IsDiskFull(io) ? ImportSurroundings.StorageLow : NotLanded, null);
        }
    }

    /// <summary>What is about to land, or null when it cannot be read or is not what was matched any more.</summary>
    private async Task<FileContent?> ReadSourceAsync(ImportFileMatch match, ImportFileEntry source, CancellationToken cancellationToken)
    {
        try
        {
            return await fileSystem.ReadContentAsync(source.Path, cancellationToken) is { } content && content.Fingerprint == match.Hash
                ? content
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A downloaded file of import job {JobId} could not be read.", match.ImportJobId);
            return null;
        }
    }

    private static readonly Failure NotLanded = new(
        "The file could not be linked or copied into the library.", FailureClass.Environment, ImportReasons.FileOperationFailed);

    /// <summary>
    /// Takes away what a landing left that is not whole. Only when it certainly is that landing's: it was not
    /// there before, and it has the content of the source. Anything else appeared meanwhile and is somebody's.
    /// </summary>
    private async Task RollbackAsync(
        ImportDrive drive,
        FileOperation operation,
        string sourcePath,
        string targetPath,
        bool isLanded,
        CancellationToken cancellationToken)
    {
        operation.MarkFailed();
        try
        {
            if (!isLanded
                && fileSystem.FileExists(targetPath)
                && await fileSystem.HasSameContentAsync(sourcePath, targetPath, cancellationToken))
            {
                await fileSystem.DeleteAsync(targetPath, cancellationToken);
            }

            if (!isLanded && !fileSystem.FileExists(targetPath))
            {
                drive.Finished.Add(targetPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Rollback could not remove partial file {Target}; manual attention needed.", targetPath);
        }

        operation.MarkRolledBack();
    }

    private async Task PersistDriveAsync(ImportDrive drive, CancellationToken cancellationToken)
    {
        var job = drive.Job;
        if (drive.IsRepeatOfTheLastAttempt)
        {
            job.ForgetRepeatedAttempt(drive.HistoryBefore, drive.OperationsBefore);
        }

        var newMatches = job.Matches.Skip(drive.MatchesBefore).ToList();
        var newHistory = job.History.Skip(drive.HistoryBefore).ToList();
        var newOperations = job.Operations.Skip(drive.OperationsBefore).ToList();
        await unitOfWork.ExecuteAsync(async token =>
        {
            // Children reached through the tracked aggregate's navigations carry client-assigned keys,
            // so EF would mis-track them as Modified — add them to their sets explicitly.
            dbContext.Matches.AddRange(newMatches);
            dbContext.History.AddRange(newHistory);
            dbContext.Operations.AddRange(newOperations);
            await dbContext.SaveChangesAsync(token);
            await underWay.EndAsync(job.Id, drive.Finished, token);
            foreach (var domainEvent in drive.Events)
            {
                await eventBus.PublishAsync(domainEvent, token);
            }
        }, cancellationToken);
    }

    private Task<ImportJob?> LoadByDownloadAsync(Guid downloadTaskId, CancellationToken cancellationToken) =>
        dbContext.Jobs
            .Include(j => j.Matches)
            .Include(j => j.Operations)
            .Include(j => j.History)
            .FirstOrDefaultAsync(j => j.DownloadTaskId == downloadTaskId, cancellationToken);

    /// <summary>One file that is a video, resolved to a unit and to a confined path, ready to be hardlinked.</summary>
    private sealed record PlannedLanding(ImportFileMatch Match, ImportFileEntry File, string TargetPath);

    /// <summary>Whether a file may land at a path now, and what was there.</summary>
    /// <param name="IsLanded">An earlier run of the same landing put the file there already.</param>
    /// <param name="SetAside">The move that made room, when an older copy was there.</param>
    private sealed record ClearedPath(bool IsClear, bool IsLanded = false, FileOperation? SetAside = null)
    {
        public static ClearedPath Free { get; } = new(IsClear: true);

        public static ClearedPath LandedBefore { get; } = new(IsClear: true, IsLanded: true);

        /// <summary>What is there stays, so nothing lands.</summary>
        public static ClearedPath Taken { get; } = new(IsClear: false);
    }

    /// <summary>
    /// One run over one job: what it finds out on the way, and how many children the job already held when it
    /// started, so only the ones this run appends are added to their EF sets.
    /// </summary>
    private sealed class ImportDrive(ImportJob job)
    {
        private readonly string? _waitedFor = job.IsWaiting ? job.ReasonCode : null;

        public ImportJob Job { get; } = job;

        public int MatchesBefore { get; } = job.Matches.Count;

        public int OperationsBefore { get; } = job.Operations.Count;

        public int HistoryBefore { get; } = job.History.Count;

        public List<IDomainEvent> Events { get; } = [];

        /// <summary>What the analyser said about each file that is about to land, by its number in the job.</summary>
        public Dictionary<int, MediaInfo> Analysed { get; } = [];

        /// <summary>Why each file that could not be landed yet could not, in the order they were met.</summary>
        public List<Failure> Waits { get; } = [];

        public long CopiedBytes { get; set; }

        /// <summary>
        /// Where the files went whose operations the job's own record tells from now on, so that what was
        /// written down before they were carried out is no longer needed.
        /// </summary>
        public HashSet<string> Finished { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// True when the job waits for the very thing it was waiting for and this run changed nothing: its
        /// history already says so.
        /// </summary>
        public bool IsRepeatOfTheLastAttempt =>
            _waitedFor is not null
            && Job.IsWaiting
            && Job.ReasonCode == _waitedFor
            && Events.Count == 0
            && Job.Matches.Count == MatchesBefore
            && Job.Operations.Skip(OperationsBefore).All(operation => !operation.Verified);

        /// <summary>Leaves one file for the next attempt.</summary>
        public void Postpone(ImportFileMatch match, string code, string reason)
        {
            match.MarkFailed(reason, code);
            Waits.Add(new Failure(reason, FailureClass.Environment, code));
        }

        public void ReportFailure(Failure why) => Events.Add(new ImportFailed(
            Job.Id, Job.IntentId, Job.AttemptId, why.Reason, why.Class.ToWire(), why.Code));
    }
}
