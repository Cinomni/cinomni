using Cinomni.Kernel.Messaging;

namespace Cinomni.Import.Messaging;

/// <summary>Stable registered names of the Import commands.</summary>
public static class ImportCommandNames
{
    public const string ProcessCompletedDownload = "import.process-completed-download";

    public const string RetryImportJob = "import.retry-job";

    public const string RepairLibraryPaths = "import.repair-library-paths";

    public const string DeleteWorkFiles = "import.delete-work-files";

    public const string RecycleReplacedFiles = "import.recycle-replaced-files";

    public const string PurgeRecycle = "import.purge-recycle";

    public const string EnqueueLibraryScans = "import.enqueue-library-scans";

    public const string ReleaseWorkFiles = "import.release-work-files";

    public const string RedriveDueImports = "import.redrive-due";

    public const string StandDownImports = "import.stand-down";

    public const string RetryImportByHand = "import.retry-by-hand";

    public const string RematchImport = "import.rematch";

    public const string DiscardImport = "import.discard";
}

/// <summary>
/// Repairs library names an earlier build wrote before the sanitiser stopped depending on the
/// platform it ran on — enqueued by an administrator, never automatically. Queued rather than run in
/// the request because it walks the library and moves files: an HTTP timeout must not abandon it
/// half-way, and the queue is what makes it survive a restart.
/// <para>
/// Idempotent by <c>repair-library-paths:{runId}</c>, with the run id minted per request. Keying on
/// the command alone would make a deliberate second pass — after an operator has cleared whatever
/// blocked the first — a duplicate the queue silently drops.
/// </para>
/// </summary>
public sealed record RepairLibraryPathsCommand(Guid RunId) : ICommand;

/// <summary>
/// Lands a completed download into the library — enqueued by Downloads' <c>DownloadCompleted</c>
/// reaction. The file operations and ffprobe run out-of-process, so the work must be recoverable and
/// retryable; idempotent by <c>process-completed-download:{downloadTaskId}</c>.
/// </summary>
/// <param name="UnitIds">
/// The catalog units the download was meant to satisfy, echoed from <c>DownloadCompleted</c>.
/// Trailing optional: the command queue persists this payload as jsonb, so an in-flight 1.x row
/// deserializes with it null and the job falls back to its work id.
/// </param>
public sealed record ProcessCompletedDownloadCommand(
    Guid DownloadTaskId,
    Guid IntentId,
    Guid AttemptId,
    Guid WorkId,
    Guid TargetId,
    string ContentPath,
    IReadOnlyList<Guid>? UnitIds = null) : ICommand;

/// <summary>
/// Drives a <c>Pending</c> import job again. It exists because
/// <c>process-completed-download:{downloadTaskId}</c> is spent the moment the first hand-off is queued and
/// the command queue drops a repeat of a spent key: without a second, separately keyed way in, a job that
/// waits, or lost part of a batch, is unreachable for the life of the installation.
/// <para>
/// Keyed by the job and by what earned it this try, never by the job alone, which would make the second
/// try a duplicate of the first: <c>:due:{ticks}</c> for the time it was due, <c>:restart:{line}</c> and
/// <c>:hand:{line}</c> for the history line a restart or an administrator wrote.
/// </para>
/// </summary>
public sealed record RetryImportJobCommand(Guid ImportJobId) : ICommand;

/// <summary>Deletes the library files of a work removed from the catalog together with its files.</summary>
public sealed record DeleteWorkFilesCommand(Guid WorkId) : ICommand;

/// <summary>
/// Sets aside the files that an import has replaced from paths of their own, now that the library plays
/// <paramref name="AssetId"/> instead. Idempotent by <c>recycle-replaced-files:{assetId}</c>.
/// </summary>
public sealed record RecycleReplacedFilesCommand(Guid AssetId) : ICommand;

/// <summary>
/// Empties the recycle folder of what has stayed past the retention window an administrator opted into.
/// Scheduled daily and a no-op while the window is zero, which is the default and means keep everything.
/// </summary>
public sealed record PurgeRecycleCommand : ICommand;

/// <summary>Queues a scan of every library folder that is due one (scheduled). It scans nothing itself.</summary>
public sealed record EnqueueLibraryScansCommand : ICommand;

/// <summary>
/// Leaves out the library folders' files of a work that was removed from the catalog. Idempotent by
/// <c>release-work-files:{workId}</c>.
/// </summary>
/// <param name="FilesDeleted">Whether the files Import landed are being deleted, so that nothing is left to leave out.</param>
public sealed record ReleaseWorkFilesCommand(Guid WorkId, bool FilesDeleted = false) : ICommand;

/// <summary>
/// Hands out every waiting import whose time has come (job <c>import.redrive-due</c>, every minute). It
/// imports nothing itself.
/// </summary>
public sealed record RedriveDueImportsCommand : ICommand;

/// <summary>
/// An acquisition attempt is over, however it ended: imports that were waiting to be tried for it stop.
/// Enqueued by Import's reaction to Acquisition's events; idempotent by <c>stand-down-imports:{eventId}</c>.
/// </summary>
/// <param name="AttemptId">Null on an event from before it was sent.</param>
public sealed record StandDownImportsCommand(Guid IntentId, Guid? AttemptId, DateTimeOffset At) : ICommand;

/// <summary>
/// An administrator asked for another try. Run in the command worker, as every drive is, so that the two
/// cannot change one job at once. Keyed by the job and by when it last changed, which drops a double click
/// and nothing else.
/// </summary>
/// <param name="RequestedAt">
/// When it was asked. A repeated delivery finds a later action of an administrator on the job, and does
/// nothing.
/// </param>
public sealed record RetryImportByHandCommand(Guid ImportJobId, DateTimeOffset RequestedAt) : ICommand;

/// <summary>What an administrator said one file of an import is.</summary>
public sealed record RematchedFile(int Seq, IReadOnlyList<Guid> UnitIds);

/// <summary>An administrator said what some files of an import are. Run and keyed like <see cref="RetryImportByHandCommand"/>.</summary>
public sealed record RematchImportCommand(
    Guid ImportJobId, IReadOnlyList<RematchedFile> Files, DateTimeOffset RequestedAt) : ICommand;

/// <summary>An administrator does not want an import. Run and keyed like <see cref="RetryImportByHandCommand"/>.</summary>
/// <param name="DeleteFiles">Whether the downloaded files go too, once nothing has to be seeded from them.</param>
public sealed record DiscardImportCommand(Guid ImportJobId, bool DeleteFiles, DateTimeOffset RequestedAt) : ICommand;
