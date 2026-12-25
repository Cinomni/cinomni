using System.ComponentModel.DataAnnotations.Schema;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Fault = Cinomni.Kernel.Failures.FailureClass;

namespace Cinomni.Import.Persistence;

/// <summary>One file the import specs picked out of a download's content path, with its fingerprint.</summary>
public sealed record ImportFileCandidate(string Path, long Size, string? Hash);

/// <summary>
/// The Import aggregate root: the <b>persisted, recoverable</b> job that lands a completed
/// download into the library (cases #7/#8/#9/#15). Its finite-state machine is pure, guarded logic —
/// an illegal transition is rejected and leaves the state untouched — and every transition is
/// appended to the history trail. The defining property is recoverability: the job, its
/// <see cref="ImportFileMatch"/>es and its <see cref="FileOperation"/>s are persisted and idempotent,
/// so a crash mid-import resumes from the last confirmed step instead of re-duplicating.
/// <para>
/// The job machine is a <b>batch</b> machine: <c>Matching → Deciding → Operating → Probing →
/// Registered</c> is traversed <em>once</em> for the whole set of files, and the per-file lifecycle
/// lives on <see cref="ImportFileMatch"/>. That is not a stylistic choice — every transition here
/// throws on a state mismatch, so looping <c>Approve</c>/<c>MarkOperated</c>/<c>Register</c> over N
/// files would throw on the second one. A movie is simply the batch of one, and the
/// <see cref="MatchedFilePath"/>/<see cref="TargetPath"/>/<see cref="AssetId"/> members are kept as
/// first-match shims so the observability surface is unchanged for it.
/// </para>
/// </summary>
public sealed class ImportJob
{
    private const int PathMaxLength = 2048;
    private const int ReasonMaxLength = 500;
    private const int TriggerMaxLength = 40;
    private const int NoteMaxLength = 500;
    private const int HashMaxLength = 128;

    public const int ReasonCodeMaxLength = 60;

    /// <summary>
    /// How long a job handed to the worker is left alone before it is handed out again. It covers the
    /// longest copy an import is likely to make, and costs nothing when it is short: a second hand-out
    /// finds the job finished and does nothing.
    /// </summary>
    public static readonly TimeSpan HandOutLease = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    /// <summary>
    /// How often a job looks whether the configured library was corrected. Not longer each time: the answer
    /// costs nothing, and whoever corrected it is watching.
    /// </summary>
    private static readonly TimeSpan ConfigurationWait = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How many times in a row a job waits for a disk, a mount or the analyser before it is left for a
    /// person: a little over a week. Long on purpose, since what it waits for is a repair somebody has to
    /// make, and what it holds is already downloaded.
    /// </summary>
    public const int MaxDeferrals = 200;

    public Guid Id { get; init; }

    /// <summary>The completed download this job imports (one job per download, used for correlation).</summary>
    public Guid DownloadTaskId { get; init; }

    /// <summary>The acquisition intent this job serves (echoed in our events so the goal advances).</summary>
    public Guid IntentId { get; init; }

    /// <summary>The acquisition attempt this job serves (echoed in our events).</summary>
    public Guid AttemptId { get; init; }

    /// <summary>The catalog work this asset belongs to (opaque correlation, carried into MediaAvailable).</summary>
    public Guid WorkId { get; init; }

    /// <summary>The monitored target this asset satisfies (opaque correlation, carried into MediaAvailable).</summary>
    public Guid TargetId { get; init; }

    public ImportJobState State { get; private set; }

    /// <summary>The staging location handed over by the completed download (content root to scan).</summary>
    public required string SourcePath { get; init; }

    /// <summary>First-match shim over <see cref="Matches"/> — the source of truth is the child.</summary>
    public string? MatchedFilePath { get; private set; }

    /// <summary>First-match shim over <see cref="Matches"/> — the source of truth is the child.</summary>
    public long MatchedFileSize { get; private set; }

    /// <summary>First-match shim over <see cref="Matches"/> — the source of truth is the child.</summary>
    public string? MatchedFileHash { get; private set; }

    /// <summary>First-landed-match shim: where the (first) file landed in the library.</summary>
    public string? TargetPath { get; private set; }

    /// <summary>First-landed-match shim: the (first) registered asset's identity.</summary>
    public Guid? AssetId { get; private set; }

    /// <summary>First-landed-match shim: the (first) file's serialized <see cref="MediaInfo"/> (jsonb).</summary>
    public string? MediaInfoJson { get; private set; }

    /// <summary>Why the job was rejected/unmatched/failed, or what it is waiting for, if it is.</summary>
    public string? Reason { get; private set; }

    /// <summary>The stable name of <see cref="Reason"/>, one of <see cref="ImportReasons"/>. Null on a job that failed before it was recorded.</summary>
    public string? ReasonCode { get; private set; }

    /// <summary>Whose fault <see cref="Reason"/> is.</summary>
    public Fault? FailureClass { get; private set; }

    /// <summary>Since when the job has been waiting for something outside it. Null while it is not.</summary>
    public DateTimeOffset? WaitingSince { get; private set; }

    /// <summary>How many times in a row the job has put itself off; it sets how long the next wait is.</summary>
    public int Deferrals { get; private set; }

    /// <summary>
    /// When the job is handed to the worker again if nothing has finished it by then. Every Pending job
    /// has one — including one that is queued or running, whose time is far enough ahead to matter only
    /// if whoever had it died — so a Pending job is never out of reach. Null on one written before this
    /// was recorded, which counts as due.
    /// </summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>
    /// Whether an administrator asked for this import. It then runs even though its goal has moved on:
    /// that is what was asked.
    /// </summary>
    public bool DrivenByHand { get; private set; }

    /// <summary>Whether an administrator discarded the import together with the files it was made of.</summary>
    public bool FilesDiscarded { get; private set; }

    /// <summary>
    /// The catalog units the acquisition asked this download to satisfy, as the hand-off carried them
    /// (jsonb). Persisted because it is the one thing a re-drive cannot reconstruct: matching is
    /// constrained to this scope, and a retry that lost it would land the extra episodes a season pack
    /// happens to ship — assets nobody asked for, against targets nobody is monitoring.
    /// Null on a job written before the scope was persisted, and on a manual import that never had one.
    /// </summary>
    public string? RequestedUnitsJson { get; private set; }

    /// <summary>
    /// How many times this import was cut short — a restart in the middle of it, or an error nobody
    /// expected — and handed back to the processor. A person's retry starts it over.
    /// </summary>
    public int RecoveryAttempts { get; private set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The files this job landed (or tried to). One for a movie, N for a season pack.</summary>
    public List<ImportFileMatch> Matches { get; } = [];

    public List<FileOperation> Operations { get; } = [];

    public List<ImportHistoryRecord> History { get; } = [];

    /// <summary>The analysed media info of the first landed file, projected from <see cref="MediaInfoJson"/>.</summary>
    [NotMapped]
    public MediaInfo? MediaInfo => MediaInfoSerializer.FromJson(MediaInfoJson);

    /// <summary>
    /// The acquisition's unit scope, projected from <see cref="RequestedUnitsJson"/>. Null — rather
    /// than empty — when the job never recorded one, because the two mean different things to the
    /// resolver: an absent scope accepts whatever the files resolve to, an empty one would too but
    /// says the acquisition asked for nothing.
    /// </summary>
    [NotMapped]
    public IReadOnlyList<Guid>? RequestedUnitIds => UnitScopeSerializer.FromJson(RequestedUnitsJson);

    /// <summary>
    /// True while this job still has work a re-drive could do: at least one file that never landed,
    /// or no file recorded at all (a crash between opening the job and matching its content). A
    /// Pending job whose every match already landed has nothing left to retry.
    /// </summary>
    [NotMapped]
    public bool HasUnfinishedWork => Matches.Count == 0 || Matches.Any(m => !m.IsSettled);

    /// <summary>True while the job waits for something outside it and will try again by itself.</summary>
    [NotMapped]
    public bool IsWaiting => State is ImportJobState.Pending && ReasonCode is not null;

    /// <summary>
    /// True while what the job waits for was missing before it touched a file. A restart does not count
    /// against such a job: nothing was cut short.
    /// </summary>
    [NotMapped]
    public bool IsWaitingForStorageOrTools => IsWaiting && ReasonCode is ImportReasons.LibraryUnavailable
        or ImportReasons.LibraryConflict or ImportReasons.LibraryNotRecognised
        or ImportReasons.StagingUnavailable or ImportReasons.StagedFilesGone
        or ImportReasons.StorageLow or ImportReasons.ProbeUnavailable;

    /// <summary>Whether the job has waited as often as it may (see <see cref="MaxDeferrals"/>).</summary>
    [NotMapped]
    public bool HasWaitedTooLong => Deferrals >= MaxDeferrals;

    /// <summary>What went wrong, or what the job waits for, as one value. Null when nothing did.</summary>
    [NotMapped]
    public Failure? LastFailure => Reason is null
        ? null
        : new Failure(Reason, FailureClass ?? Fault.Release, ReasonCode);

    /// <summary>
    /// How many times an import that was cut short is driven again before it is parked for a person. Five,
    /// which is the command queue's own attempt ceiling: a job that has survived five whole restarts
    /// without landing is not waiting on a transient condition.
    /// </summary>
    public const int MaxRecoveryAttempts = 5;

    /// <summary>Whether this job has spent its automatic re-drives (see <see cref="ExhaustRecovery"/>).</summary>
    [NotMapped]
    public bool IsRecoveryExhausted => RecoveryAttempts >= MaxRecoveryAttempts;

    /// <summary>A job is done once it registers, is rejected, or fails to match (the last two reopenable).</summary>
    public bool IsTerminal => State is ImportJobState.Registered or ImportJobState.Rejected;

    /// <summary>Creates a job in <see cref="ImportJobState.Pending"/> from a completed download.</summary>
    /// <param name="requestedUnitIds">
    /// The catalog units the acquisition asked for, recorded so a re-drive after a restart resolves
    /// files against the same scope the first drive did. Optional and trailing: a manual import has
    /// no acquisition scope.
    /// </param>
    public static ImportJob Create(
        Guid downloadTaskId,
        Guid intentId,
        Guid attemptId,
        Guid workId,
        Guid targetId,
        string sourcePath,
        DateTimeOffset now,
        IReadOnlyList<Guid>? requestedUnitIds = null)
    {
        var job = new ImportJob
        {
            Id = Uuid7.New(),
            DownloadTaskId = downloadTaskId,
            IntentId = intentId,
            AttemptId = attemptId,
            WorkId = workId,
            TargetId = targetId,
            State = ImportJobState.Pending,
            SourcePath = Text.Truncate(sourcePath, PathMaxLength)!,
            RequestedUnitsJson = UnitScopeSerializer.ToJson(requestedUnitIds),
            CreatedAt = now,
            UpdatedAt = now,
            NextAttemptAt = now + HandOutLease,
        };

        job.History.Add(new ImportHistoryRecord
        {
            ImportJobId = job.Id,
            Seq = 0,
            FromState = ImportJobState.Pending,
            ToState = ImportJobState.Pending,
            Trigger = "ProcessCompletedDownload",
            OccurredAt = now,
            Note = null,
        });

        return job;
    }

    /// <summary>Pending → Matching: start matching the content to the units it serves.</summary>
    public void BeginMatching(DateTimeOffset now) =>
        Transition(ImportJobState.Pending, ImportJobState.Matching, "BeginMatching", now, null);

    /// <summary>
    /// Matching → Deciding: the specs picked <paramref name="candidates"/> out of the content path.
    /// <b>Upserts by source path</b>: a re-drive reuses the existing match — and therefore its already
    /// minted, already registered asset id — instead of recording the file a second time.
    /// </summary>
    public IReadOnlyList<ImportFileMatch> RecordMatches(IReadOnlyList<ImportFileCandidate> candidates, DateTimeOffset now)
    {
        RequireState(ImportJobState.Matching, ImportJobState.Deciding);
        var recorded = UpsertMatches(candidates);
        ShimFirstMatch(recorded[0]);
        RecordTransition(ImportJobState.Deciding, "RecordMatch", now, Note(recorded));
        return recorded;
    }

    /// <summary>Single-file convenience over <see cref="RecordMatches"/> (the movie batch of one).</summary>
    public ImportFileMatch RecordMatch(string matchedFilePath, long size, string hash, DateTimeOffset now) =>
        RecordMatches([new ImportFileCandidate(matchedFilePath, size, hash)], now)[0];

    /// <summary>Matching → Unmatched: no acceptable file was found (queued for manual import).</summary>
    public void MarkUnmatched(string reason, DateTimeOffset now) =>
        MarkUnmatched(new Failure(reason, Code: ImportReasons.NothingMatched), now);

    /// <inheritdoc cref="MarkUnmatched(string, DateTimeOffset)"/>
    public void MarkUnmatched(Failure why, DateTimeOffset now)
    {
        Transition(ImportJobState.Matching, ImportJobState.Unmatched, "Unmatched", now, why.Reason);
        Explain(why);
    }

    /// <summary>Deciding → Operating: the specs approved the batch; the per-file operations are planned next.</summary>
    public void Approve(DateTimeOffset now) =>
        Transition(ImportJobState.Deciding, ImportJobState.Operating, "Approve", now, null);

    /// <summary>
    /// Plans one recoverable operation for one matched file while the batch is in
    /// <see cref="ImportJobState.Operating"/>, and attaches it to the match so a later re-drive can
    /// tell an already-verified file from one that still has to be linked.
    /// </summary>
    public FileOperation PlanOperation(ImportFileMatch match, FileOperationType type, string targetPath)
    {
        if (State != ImportJobState.Operating)
        {
            throw new InvalidOperationException(
                $"A file operation may only be planned while Operating (job {Id} is {State}).");
        }

        var operation = FileOperation.Plan(Id, Operations.Count, type, match.SourcePath, targetPath);
        Operations.Add(operation);
        match.AttachOperation(operation.Seq, targetPath);
        return operation;
    }

    /// <summary>
    /// Plans setting aside the file at <paramref name="libraryPath"/>, where one of the download is about to
    /// land, at the moment it is done.
    /// </summary>
    public FileOperation PlanSettingAside(string libraryPath, string recyclePath, FileContent content, DateTimeOffset now)
    {
        RequireState(ImportJobState.Operating, ImportJobState.Probing);
        var operation = FileOperation.PlanRecycling(Id, Operations.Count, libraryPath, recyclePath, content, now);
        Operations.Add(operation);
        return operation;
    }

    /// <summary>Deciding → Rejected: import specs rejected the batch (explained, reopenable via ManualImport).</summary>
    public void Reject(string reason, DateTimeOffset now) =>
        Reject(new Failure(reason, Code: ImportReasons.Rejected), now);

    /// <inheritdoc cref="Reject(string, DateTimeOffset)"/>
    public void Reject(Failure why, DateTimeOffset now)
    {
        Transition(ImportJobState.Deciding, ImportJobState.Rejected, "Reject", now, why.Reason);
        Explain(why);
    }

    /// <summary>Operating → Probing: at least one file landed and verified. Records where the first one landed.</summary>
    public void MarkOperated(DateTimeOffset now)
    {
        RequireState(ImportJobState.Operating, ImportJobState.Probing);
        foreach (var match in Matches.Where(m => m.State == ImportFileMatchState.Operated))
        {
            match.RecordLanding(now);
        }

        var landed = Matches.FirstOrDefault(m => m.IsLanded) ?? Matches.FirstOrDefault(m => m.IsSettled);
        TargetPath = Text.Truncate(landed?.TargetPath, PathMaxLength);
        RecordTransition(ImportJobState.Probing, "Operated", now, TargetPath);
    }

    /// <summary>
    /// Operating → Pending: no file landed. The job is not lost — it returns to Pending to retry,
    /// and the files that already verified keep their state so the retry does not
    /// re-link them.
    /// </summary>
    public void MarkOperationFailed(string reason, DateTimeOffset now) =>
        MarkOperationFailed(OutsideFailure(reason), now);

    /// <inheritdoc cref="MarkOperationFailed(string, DateTimeOffset)"/>
    public void MarkOperationFailed(Failure why, DateTimeOffset now)
    {
        Transition(ImportJobState.Operating, ImportJobState.Pending, "OperationFailed", now, why.Reason);
        Wait(why, now);
    }

    /// <summary>
    /// Probing → Pending: part of the batch landed and was registered, part did not. The batch is
    /// not complete, so the job is not <see cref="ImportJobState.Registered"/>; it is not lost
    /// either — it returns to Pending, and a re-drive replans only the files that failed because the
    /// registered ones are already <see cref="ImportFileMatch.IsLanded"/>.
    /// </summary>
    public void MarkPartiallyRegistered(string reason, DateTimeOffset now) =>
        MarkPartiallyRegistered(OutsideFailure(reason), now);

    /// <inheritdoc cref="MarkPartiallyRegistered(string, DateTimeOffset)"/>
    public void MarkPartiallyRegistered(Failure why, DateTimeOffset now)
    {
        Transition(ImportJobState.Probing, ImportJobState.Pending, "PartiallyRegistered", now, why.Reason);
        Wait(why, now);
    }

    /// <summary>
    /// Pending, Matching or Deciding → Pending: something the import needs is not there — a folder, room on the
    /// disk, the analyser — so it is put off, for longer each time. The history gets one line per problem
    /// rather than one per look: a disk that is away for a day is one thing that happened.
    /// </summary>
    public void Defer(Failure why, DateTimeOffset now)
    {
        if (State is not (ImportJobState.Pending or ImportJobState.Matching or ImportJobState.Deciding))
        {
            throw new InvalidOperationException($"Import job {Id} cannot be put off while it is {State}.");
        }

        if (State is not ImportJobState.Pending || ReasonCode != why.Code)
        {
            RecordTransition(ImportJobState.Pending, "Deferred", now, why.Reason);
        }

        Wait(why, now);
        UpdatedAt = now;
    }

    /// <summary>
    /// The import stopped on an error nobody expected, as often as its command is retried. It is put off
    /// like any other wait and counted as cut short, so that one that always fails ends.
    /// </summary>
    public void FailUnexpectedly(string reason, DateTimeOffset now)
    {
        RecoveryAttempts += 1;
        Defer(new Failure(reason, Fault.Environment, ImportReasons.ProcessingFailed), now);
    }

    /// <summary>
    /// Plans setting aside a file that one this job landed has replaced from a path of its own. Unlike what
    /// <see cref="PlanOperation"/> plans, it comes after the landing and moves no file of the download.
    /// </summary>
    public FileOperation PlanRecycling(string replacedPath, string recyclePath, FileContent content, DateTimeOffset now)
    {
        if (!Matches.Any(match => match.State == ImportFileMatchState.Registered))
        {
            throw new InvalidOperationException($"Job {Id} has registered nothing that could have replaced a file.");
        }

        var operation = FileOperation.PlanRecycling(Id, Operations.Count, replacedPath, recyclePath, content, now);
        Operations.Add(operation);
        return operation;
    }

    /// <summary>
    /// Writes down that a run which was cut short had set a file aside, and that it stays so. The job may have
    /// ended since: what happened to a file of the library is told whatever became of the import.
    /// </summary>
    public FileOperation RecordSetAside(string libraryPath, string recyclePath, FileContent content, DateTimeOffset at)
    {
        var operation = FileOperation.PlanRecycling(Id, Operations.Count, libraryPath, recyclePath, content, at);
        operation.MarkVerified();
        Operations.Add(operation);
        return operation;
    }

    /// <summary>
    /// Drops the history lines and operations past the given counts: what an attempt wrote that ended
    /// where the one before it did, landing nothing new. A job that looks at the same problem every hour
    /// for a week has one thing to tell, not a hundred and seventy. Called before they are ever saved.
    /// </summary>
    internal void ForgetRepeatedAttempt(int historyBefore, int operationsBefore)
    {
        var dropped = Operations.Skip(operationsBefore).Select(o => o.Seq).ToHashSet();
        foreach (var match in Matches.Where(m => m.OperationSeq is { } seq && dropped.Contains(seq)))
        {
            match.DetachOperation();
        }

        History.RemoveRange(historyBefore, History.Count - historyBefore);
        Operations.RemoveRange(operationsBefore, Operations.Count - operationsBefore);
    }

    /// <summary>Hands the job to the worker: whoever looks for due jobs leaves it alone for a while.</summary>
    public void HandOut(DateTimeOffset now) => NextAttemptAt = now + HandOutLease;

    /// <summary>
    /// Ends the wait early: the job is looked at with the next round. Whatever it waits for may well have
    /// been fixed by whoever restarted the application.
    /// </summary>
    public void LookAgainNow(DateTimeOffset now)
    {
        if (State is ImportJobState.Pending && NextAttemptAt > now)
        {
            NextAttemptAt = now;
        }
    }

    /// <summary>
    /// Probing → Registered: the whole batch is done. Returns the files <b>this call</b> announced, so the
    /// caller publishes one <c>MediaAvailable</c> per newly registered file and never re-announces one an
    /// earlier drive already did.
    /// </summary>
    public IReadOnlyList<ImportFileMatch> Register(DateTimeOffset now)
    {
        RequireState(ImportJobState.Probing, ImportJobState.Registered);
        var announced = RegisterProbedFiles();
        AssetId ??= Matches.FirstOrDefault(m => m.DuplicateOfAssetId is not null)?.DuplicateOfAssetId;
        RecordTransition(ImportJobState.Registered, "Register", now, Note([.. Matches.Where(m => m.IsSettled)]));
        StartOver();
        return announced;
    }

    /// <summary>
    /// Announces every probed file under the asset id minted when it was first matched, <b>without
    /// closing the batch</b>, and returns the files this call announced.
    /// <para>
    /// A season pack that loses one file must still register the nine that landed. Withholding them
    /// leaves real files inside the library tree that no module — not Library, not Catalog, not
    /// Monitoring — has ever heard of: orphans the platform will happily re-download, and which no
    /// later drive can announce either, because the file is already on disk and verified.
    /// </para>
    /// </summary>
    public IReadOnlyList<ImportFileMatch> RegisterProbedFiles()
    {
        var announced = Matches.Where(m => m.State == ImportFileMatchState.Probed).ToList();
        foreach (var match in announced)
        {
            match.MarkRegistered();
        }

        var registered = RegisteredMatches();
        AssetId = registered.Count == 0 ? null : registered[0].AssetId;
        MediaInfoJson = registered.Count == 0 ? null : registered[0].MediaInfoJson;
        return announced;
    }

    /// <summary>
    /// Claims this job for one startup re-drive and returns the attempt number that claim earned.
    /// The state does not move — the job is and stays <see cref="ImportJobState.Pending"/> until the
    /// drive itself runs — but the trail records that the platform decided to try again, and why the
    /// job was reachable at all.
    /// <para>
    /// The history line it writes is what makes the retry command's idempotency key unique per attempt,
    /// so it is claimed <b>before</b> the command is queued and is committed with it.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The job is not Pending, or it has no re-drives left (<see cref="IsRecoveryExhausted"/>).
    /// </exception>
    public int BeginRecovery(DateTimeOffset now)
    {
        if (State is not ImportJobState.Pending)
        {
            throw new InvalidOperationException(
                $"Only a Pending import job can be re-driven by recovery (job {Id} is {State}).");
        }

        if (IsRecoveryExhausted)
        {
            throw new InvalidOperationException(
                $"Import job {Id} has spent its {MaxRecoveryAttempts} recovery attempts.");
        }

        RecoveryAttempts += 1;
        RecordTransition(ImportJobState.Pending, "RecoverPending", now, $"restart re-drive {RecoveryAttempts}");
        HandOut(now);
        return RecoveryAttempts;
    }

    /// <summary>
    /// Pending → Unmatched: the platform has stopped trying to re-drive this job on its own.
    /// <para>
    /// Something has to say so. A job that can never land — a permission the process does not have, a
    /// disk with no room, a target path that keeps colliding — is otherwise re-driven at every start
    /// for the life of the installation: another history line, another queued command and another full
    /// scan and hardlink attempt over the staging tree each time, with nothing in the state to
    /// distinguish "will never succeed" from "waiting to be tried again".
    /// </para>
    /// <para>
    /// <see cref="ImportJobState.Unmatched"/> and not a new terminal state, because this is exactly
    /// what that state already means to the rest of the product: done being driven automatically, and
    /// reopenable by a person through <see cref="ManualImport"/>. The reason is persisted, so what an
    /// operator is shown is why it stopped rather than that it stopped.
    /// </para>
    /// </summary>
    public void ExhaustRecovery(string reason, DateTimeOffset now) =>
        ExhaustRecovery(new Failure(reason, Fault.Environment, ImportReasons.InterruptedTooOften), now);

    /// <inheritdoc cref="ExhaustRecovery(string, DateTimeOffset)"/>
    public void ExhaustRecovery(Failure why, DateTimeOffset now)
    {
        Transition(ImportJobState.Pending, ImportJobState.Unmatched, "RecoveryExhausted", now, why.Reason);
        Explain(why);
    }

    /// <summary>
    /// Pending → Unmatched: the goal this import was for no longer waits for it — it was met another way,
    /// given up or cancelled — so nothing is landed. What landed before stays, and an administrator can
    /// still ask for the rest.
    /// </summary>
    public void StandDown(string reason, DateTimeOffset now)
    {
        Transition(ImportJobState.Pending, ImportJobState.Unmatched, "GoalMovedOn", now, reason);
        Explain(new Failure(reason, Fault.Manual, ImportReasons.GoalMovedOn));
    }

    // -- what an administrator can do ------------------------------------------------------------

    /// <summary>The history triggers an administrator's actions write.</summary>
    internal const string RetriedByHand = "RetriedByHand";

    internal const string RematchedByHand = "RematchedByHand";

    internal const string DiscardedByHand = "DiscardedByHand";

    /// <summary>
    /// Whether the import can be tried again: it is waiting, or it ended without landing everything. One
    /// whose files were deleted with it has nothing left to try.
    /// </summary>
    [NotMapped]
    public bool CanRetry =>
        !FilesDiscarded && State is (ImportJobState.Pending or ImportJobState.Unmatched or ImportJobState.Rejected);

    /// <summary>
    /// Whether an administrator can say what its files are. Also true of a finished import that left
    /// files out, which is how the one episode of a pack nobody could name gets in.
    /// </summary>
    [NotMapped]
    public bool CanRematch => TakesRematch && Matches.Any(m => !m.IsSettled);

    /// <summary><see cref="CanRematch"/> as far as the job itself goes, for a caller that did not load its files.</summary>
    [NotMapped]
    internal bool TakesRematch =>
        !FilesDiscarded
        && State is (ImportJobState.Pending or ImportJobState.Unmatched or ImportJobState.Rejected or ImportJobState.Registered);

    /// <summary>Whether the import can be given up for good. One that landed is in the library, and is removed there.</summary>
    [NotMapped]
    public bool CanDiscard =>
        !FilesDiscarded && State is (ImportJobState.Pending or ImportJobState.Unmatched or ImportJobState.Rejected);

    /// <summary>
    /// Pending, Unmatched or Rejected → Pending: an administrator asked for another try. Everything the
    /// job had counted against itself is forgotten, and it no longer matters whether its goal moved on.
    /// </summary>
    /// <param name="now">When it is carried out.</param>
    /// <param name="requestedAt">
    /// When it was asked for, which is what its line in the history says: actions are ordered by when
    /// they were asked for, and not by when the worker got to them.
    /// </param>
    public void RetryByHand(DateTimeOffset now, DateTimeOffset? requestedAt = null)
    {
        if (!CanRetry)
        {
            throw new InvalidOperationException($"Import job {Id} is {State} and cannot be tried again.");
        }

        ReopenByHand(RetriedByHand, now, null, requestedAt);
    }

    /// <summary>
    /// → Pending, with what an administrator said each of the named files is. They are imported as that
    /// from now on, whatever their names say.
    /// </summary>
    public void RematchByHand(
        IReadOnlyDictionary<int, ChosenUnits> chosen, DateTimeOffset now, DateTimeOffset? requestedAt = null)
    {
        if (!CanRematch || chosen.Count == 0 || chosen.Keys.Any(seq => !Matches.Any(m => m.Seq == seq && !m.IsSettled)))
        {
            throw new InvalidOperationException($"Import job {Id} is {State} and has no such files to match again.");
        }

        foreach (var match in Matches)
        {
            if (chosen.TryGetValue(match.Seq, out var units))
            {
                match.ChooseUnits(units);
            }
        }

        ReopenByHand(RematchedByHand, now, chosen.Count == 1 ? "1 file" : $"{chosen.Count} files", requestedAt);
    }

    /// <summary>
    /// Pending, Unmatched or Rejected → Rejected: an administrator does not want this import. It is not
    /// tried again by itself. One already discarded can be again, to delete the files that were kept.
    /// </summary>
    /// <param name="withFiles">Whether the downloaded files go too, which leaves nothing to retry.</param>
    public void DiscardByHand(bool withFiles, DateTimeOffset now, DateTimeOffset? requestedAt = null)
    {
        if (!CanDiscard)
        {
            throw new InvalidOperationException($"Import job {Id} is {State} and cannot be discarded.");
        }

        const string reason = "An administrator discarded this import.";
        FilesDiscarded = withFiles;
        RecordTransition(ImportJobState.Rejected, DiscardedByHand, now, withFiles ? "with its files" : "files kept", requestedAt);
        Explain(new Failure(reason, Fault.Manual, ImportReasons.Discarded));
    }

    private void ReopenByHand(string trigger, DateTimeOffset now, string? note, DateTimeOffset? requestedAt)
    {
        DrivenByHand = true;
        RecoveryAttempts = 0;
        RecordTransition(ImportJobState.Pending, trigger, now, note, requestedAt);
        StartOver();
        HandOut(now);
    }

    /// <summary>Unmatched → Deciding: a manual import supplied the file to land (reopens the job).</summary>
    public void ManualImport(string matchedFilePath, long size, string hash, DateTimeOffset now)
    {
        RequireState(ImportJobState.Unmatched, ImportJobState.Deciding);
        var recorded = UpsertMatches([new ImportFileCandidate(matchedFilePath, size, hash)]);
        ShimFirstMatch(recorded[0]);
        RecordTransition(ImportJobState.Deciding, "ManualImport", now, matchedFilePath);
    }

    private IReadOnlyList<ImportFileMatch> UpsertMatches(IReadOnlyList<ImportFileCandidate> candidates)
    {
        if (candidates.Count == 0)
        {
            throw new ArgumentException("An import job cannot record an empty set of files.", nameof(candidates));
        }

        var recorded = new List<ImportFileMatch>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var existing = Matches.FirstOrDefault(
                m => string.Equals(m.SourcePath, candidate.Path, StringComparison.Ordinal));
            if (existing is not null)
            {
                // Reuse the row — and therefore the asset id it already minted (and may already have
                // registered). Re-minting here is what breaks ux_media_versions_full_path on a retry.
                existing.RefreshFingerprint(candidate.Size, candidate.Hash);
                existing.Reopen();
                recorded.Add(existing);
                continue;
            }

            var match = ImportFileMatch.Plan(Id, Matches.Count, candidate.Path, candidate.Size, candidate.Hash);
            Matches.Add(match);
            recorded.Add(match);
        }

        return recorded;
    }

    private IReadOnlyList<ImportFileMatch> RegisteredMatches() =>
        [.. Matches.Where(m => m.State == ImportFileMatchState.Registered)];

    private void ShimFirstMatch(ImportFileMatch match)
    {
        MatchedFilePath = Text.Truncate(match.SourcePath, PathMaxLength);
        MatchedFileSize = match.Size;
        MatchedFileHash = Text.Truncate(match.Hash, HashMaxLength);
    }

    private static Failure OutsideFailure(string reason) =>
        new(reason, Fault.Environment, ImportReasons.FileOperationFailed);

    /// <summary>Records why the job stopped. It is over, so nothing is waited for any more.</summary>
    private void Explain(Failure why)
    {
        StartOver();
        Reason = Text.Truncate(why.Reason, ReasonMaxLength);
        ReasonCode = Text.Truncate(why.Code, ReasonCodeMaxLength);
        FailureClass = why.Class;
    }

    /// <summary>
    /// Records what the job waits for, and when it looks again: one minute, doubling up to an hour. A library
    /// that may not be written to is not counted, because nothing was tried and the job must still be there
    /// when somebody corrects the configuration, however long that takes.
    /// </summary>
    private void Wait(Failure why, DateTimeOffset now)
    {
        Reason = Text.Truncate(why.Reason, ReasonMaxLength);
        ReasonCode = Text.Truncate(why.Code, ReasonCodeMaxLength);
        FailureClass = why.Class;
        WaitingSince ??= now;
        if (why.Code is ImportReasons.LibraryConflict or ImportReasons.LibraryNotRecognised)
        {
            NextAttemptAt = now + ConfigurationWait;
            return;
        }

        NextAttemptAt = now + WaitAfter(Deferrals);
        Deferrals += 1;
    }

    private static TimeSpan WaitAfter(int deferrals)
    {
        // Capped before the shift: past six doublings the answer is the hour anyway.
        var wait = FirstWait * (1L << Math.Min(deferrals, 6));
        return wait < LongestWait ? wait : LongestWait;
    }

    private void StartOver()
    {
        Reason = null;
        ReasonCode = null;
        FailureClass = null;
        WaitingSince = null;
        Deferrals = 0;
        NextAttemptAt = null;
    }

    private static string Note(IReadOnlyList<ImportFileMatch> matches) => matches.Count switch
    {
        0 => "no files",
        1 => matches[0].SourcePath,
        _ => $"{matches.Count} files",
    };

    private void Transition(ImportJobState from, ImportJobState to, string trigger, DateTimeOffset now, string? note)
    {
        RequireState(from, to);
        RecordTransition(to, trigger, now, note);
    }

    /// <summary>Guards a transition <b>before</b> anything is mutated, so a rejected one changes nothing.</summary>
    private void RequireState(ImportJobState from, ImportJobState to)
    {
        if (State != from)
        {
            throw new InvalidOperationException(
                $"Illegal import transition {State}→{to} (expected from {from}) for job {Id}.");
        }
    }

    /// <summary>
    /// The seq of the next history line: one past the highest loaded, never one past the last in the list.
    /// EF Core loads an included collection in no particular order, and two lines written at the same
    /// moment came back out of order — numbering after the last row then reused a seq that existed, the
    /// save failed on the key every time, and the change it carried never landed.
    /// </summary>
    private int NextSeq() => History.Count == 0 ? 0 : History.Max(h => h.Seq) + 1;

    private void RecordTransition(
        ImportJobState to, string trigger, DateTimeOffset now, string? note, DateTimeOffset? lineAt = null)
    {
        var seq = NextSeq();
        History.Add(new ImportHistoryRecord
        {
            ImportJobId = Id,
            Seq = seq,
            FromState = State,
            ToState = to,
            Trigger = Text.Truncate(trigger, TriggerMaxLength)!,
            OccurredAt = lineAt ?? now,
            Note = Text.Truncate(note, NoteMaxLength),
        });
        State = to;
        UpdatedAt = now;
    }
}
