using Cinomni.Kernel.Messaging;

namespace Cinomni.Downloads.Messaging;

/// <summary>Stable registered names of the Downloads commands.</summary>
public static class DownloadCommandNames
{
    public const string AddDownload = "downloads.add-download";
    public const string SaveCheckpoints = "downloads.save-checkpoints";
    public const string TrimCheckpoints = "downloads.trim-checkpoints";
    public const string CheckTunnel = "downloads.check-tunnel";
    public const string CheckStorage = "downloads.check-storage";
    public const string AdvanceUsenet = "downloads.advance-usenet";
    public const string RemoveGoalDownloads = "downloads.remove-goal-downloads";
    public const string DiscardFiles = "downloads.discard-files";
}

/// <summary>
/// Hands a selected release off to the engine (⇠ Acquisition's <c>DownloadQueued</c>). Recoverable
/// and idempotent per attempt: re-running reuses the existing download task.
/// </summary>
/// <param name="UnitIds">
/// The catalog units this download serves, echoed from <c>DownloadQueued</c> and persisted on the
/// task. Trailing optional: the command queue persists this payload as jsonb, so an in-flight 1.x
/// row deserializes with it null and the task falls back to its work id — the movie unit.
/// </param>
public sealed record AddDownloadCommand(
    Guid AttemptId,
    Guid IntentId,
    Guid WorkId,
    Guid TargetId,
    string ReleaseGuid,
    string DownloadUrl,
    IReadOnlyList<Guid>? UnitIds = null,
    string? Protocol = null) : ICommand;

/// <summary>
/// Periodic checkpoint: saves fresh resume data for every active task so a restart can resume
/// without a full recheck. Parameterless — driven by the platform scheduler.
/// </summary>
public sealed record SaveCheckpointsCommand : ICommand;

/// <summary>
/// The counterpart of <see cref="SaveCheckpointsCommand"/>: releases the resume blob of a download
/// that finished long enough ago that it will never be resumed. The task row itself — the audit trail
/// — is untouched. Parameterless: driven by the platform scheduler.
/// </summary>
public sealed record TrimCheckpointsCommand : ICommand;

/// <summary>
/// Asks the sidecar where its traffic is going and, when that has changed for long enough, holds or
/// releases the downloads. Parameterless — driven by the platform scheduler, and only registered when
/// a tunnel is configured. Idempotent: a re-run that observes the same thing writes a streak counter
/// and nothing else, and a re-run of the transition itself is refused by the state row.
/// </summary>
public sealed record CheckTunnelCommand : ICommand;

/// <summary>
/// Asks the storage guard whether the staging disk still takes writes, and holds or releases the
/// downloads to match. Parameterless — driven by the platform scheduler. Idempotent: a run that finds
/// the downloads already as the disk wants them writes nothing.
/// </summary>
public sealed record CheckStorageCommand : ICommand;

/// <summary>
/// Advances one in-flight Usenet download a short way. Parameterless and scheduled: a restart picks
/// the same rows up again, and a tick that finds nothing to do writes nothing.
/// </summary>
public sealed record AdvanceUsenetCommand : ICommand;

/// <summary>
/// Drops every torrent a cancelled acquisition goal claimed — its work was removed from the catalog.
/// Idempotent: a task already removed is skipped, so a redelivery changes nothing.
/// </summary>
/// <param name="DeleteFiles">Whether the downloaded files are deleted along with the torrent.</param>
/// <param name="AttemptId">
/// Only this attempt's claim: an attempt a person called off, with the goal still wanting content. Null,
/// on a command queued by an earlier version, means every claim of the goal.
/// </param>
/// <param name="InFlightOnly">
/// Leave finished and seeding downloads alone: the goal was met some other way, and only a transfer still
/// moving is wasted.
/// </param>
/// <param name="LastAttemptId">
/// The goal's last attempt, when known. Its release may still be on its way here, in a command that has not
/// run; it is remembered as called off, so that the command starts nothing when it does.
/// </param>
public sealed record RemoveGoalDownloadsCommand(
    Guid IntentId, bool DeleteFiles, Guid? AttemptId = null, bool InFlightOnly = false, Guid? LastAttemptId = null) : ICommand;

/// <summary>
/// Deletes the files of a finished download whose import an administrator discarded, once nothing has to be
/// seeded from them. Idempotent: files already deleted, or already due to be, change nothing.
/// </summary>
public sealed record DiscardFilesCommand(Guid DownloadTaskId) : ICommand;
