using System.ComponentModel.DataAnnotations.Schema;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>What an administrator said a file is: the units it serves, and the numbers its name is made of.</summary>
public sealed record ChosenUnits(IReadOnlyList<Guid> UnitIds, int? SeasonNumber, IReadOnlyList<int> EpisodeNumbers);

/// <summary>
/// One file matched inside an import job, keyed
/// <c>(ImportJobId, Seq)</c> exactly like <see cref="FileOperation"/> and
/// <see cref="ImportHistoryRecord"/>. <b>All</b> per-file state lives here: where the file came from,
/// its fingerprint, where it landed, the catalog units it serves, its ffprobe result and the asset it
/// registered as. The job root keeps only first-match shims for the observability surface.
/// <para>
/// <see cref="AssetId"/> is minted <b>once</b>, when the match is first recorded, and persisted. It is
/// deliberately not re-minted on a retry: <c>ux_media_versions_full_path</c> is unique on the landed
/// path, so a fresh id would slip past Library's asset-id idempotency and then fail the whole unit of
/// work on the duplicate version.
/// </para>
/// <para>
/// A match may carry <b>several</b> <see cref="UnitIds"/>: a file named <c>S01E01-E02</c> is one
/// physical file serving two episodes, and the unique index on the version path makes two assets for
/// one file impossible. Playback of such a file therefore always starts at the beginning; per-episode
/// offsets are explicitly deferred.
/// </para>
/// </summary>
public sealed class ImportFileMatch
{
    private const int PathMaxLength = 2048;
    private const int HashMaxLength = 128;
    private const int ReasonMaxLength = 500;

    public Guid ImportJobId { get; init; }

    /// <summary>Ordinal within the job (a season pack records several; a movie records one).</summary>
    public int Seq { get; init; }

    /// <summary>The file inside the download's content path this match covers.</summary>
    public required string SourcePath { get; init; }

    /// <summary>Size in bytes, used to verify the file operation landed intact.</summary>
    public long Size { get; private set; }

    /// <summary>Content fingerprint — matching is by content, not name.</summary>
    public string? Hash { get; private set; }

    /// <summary>Where the file landed in the library (set once its operation verifies).</summary>
    public string? TargetPath { get; private set; }

    /// <summary>
    /// When it landed. Null on a row an earlier version wrote: its job says roughly when that was.
    /// </summary>
    public DateTimeOffset? LandedAt { get; private set; }

    /// <summary>
    /// When the content that landed had been written, as the file in the library said right afterwards. With
    /// <see cref="Hash"/> it is what tells that file from another one under its name. Null on a row an earlier
    /// version wrote, and when the disk did not say.
    /// </summary>
    public DateTimeOffset? LandedContentWrittenAt { get; private set; }

    /// <summary>The <see cref="FileOperation.Seq"/> planned for this file, if one was planned yet.</summary>
    public int? OperationSeq { get; private set; }

    /// <summary>The asset identity this file registers as. Minted once, reused on every retry.</summary>
    public Guid AssetId { get; init; }

    /// <summary>The catalog units this file serves (one episode, two for a multi-episode file, or the work).</summary>
    public Guid[] UnitIds { get; private set; } = [];

    /// <summary>Season the file belongs to, when it was resolved to one. Null on the movie path.</summary>
    public int? SeasonNumber { get; private set; }

    /// <summary>Episodes the file covers, when they were resolved. Empty on the movie path.</summary>
    public int[] EpisodeNumbers { get; private set; } = [];

    /// <summary>Serialized <see cref="Contracts.MediaInfo"/> (jsonb). Read through <see cref="MediaInfo"/>.</summary>
    public string? MediaInfoJson { get; private set; }

    public ImportFileMatchState State { get; private set; } = ImportFileMatchState.Planned;

    /// <summary>Why this file failed or resolved to nothing, if it did.</summary>
    public string? Reason { get; private set; }

    /// <summary>The stable name of <see cref="Reason"/>, one of <see cref="ImportReasons"/>, when it has one.</summary>
    public string? ReasonCode { get; private set; }

    /// <summary>True once an administrator said what this file is; its name is not asked any more.</summary>
    public bool UnitsChosenByHand { get; private set; }

    /// <summary>
    /// The asset that already holds this very content, when another import put it in the library first.
    /// This file is then neither landed nor registered: the same content twice is one asset.
    /// </summary>
    public Guid? DuplicateOfAssetId { get; private set; }

    /// <summary>The analysed media info, projected from <see cref="MediaInfoJson"/>.</summary>
    [NotMapped]
    public MediaInfo? MediaInfo => MediaInfoSerializer.FromJson(MediaInfoJson);

    /// <summary>True once the file is physically in the library — it must never be re-linked.</summary>
    [NotMapped]
    public bool IsLanded => State is ImportFileMatchState.Operated
        or ImportFileMatchState.Probed
        or ImportFileMatchState.Registered;

    /// <summary>True once nothing is left to do for the file: it is in the library, by this import or by another.</summary>
    [NotMapped]
    public bool IsSettled => IsLanded || State is ImportFileMatchState.AlreadyRegistered;

    /// <summary><see cref="IsSettled"/> for a predicate that has to run as SQL.</summary>
    internal static readonly ImportFileMatchState[] SettledStates =
    [
        ImportFileMatchState.Operated, ImportFileMatchState.Probed, ImportFileMatchState.Registered,
        ImportFileMatchState.AlreadyRegistered,
    ];

    /// <summary>Records a newly matched file, minting the asset id that every retry will reuse.</summary>
    public static ImportFileMatch Plan(Guid importJobId, int seq, string sourcePath, long size, string? hash) =>
        new()
        {
            ImportJobId = importJobId,
            Seq = seq,
            SourcePath = Text.Truncate(sourcePath, PathMaxLength)!,
            Size = size,
            Hash = Text.Truncate(hash, HashMaxLength),
            AssetId = Uuid7.New(),
            State = ImportFileMatchState.Planned,
        };

    /// <summary>
    /// Refreshes the fingerprint of an already-recorded file (a re-drive re-scans the content). Not of one that
    /// is in the library: what landed is what was written down then. The download is as a rule another name of
    /// the same file, so whoever writes over the one in the library changes it here too.
    /// </summary>
    public void RefreshFingerprint(long size, string? hash)
    {
        if (IsSettled)
        {
            return;
        }

        Size = size;
        Hash = Text.Truncate(hash, HashMaxLength);
    }

    /// <summary>Records the catalog units this file serves, with the numbers a consumer needs to name it.</summary>
    public void ResolveUnits(IReadOnlyList<Guid> unitIds, int? seasonNumber, IReadOnlyList<int> episodeNumbers)
    {
        UnitIds = [.. unitIds];
        SeasonNumber = seasonNumber;
        EpisodeNumbers = [.. episodeNumbers];
    }

    /// <summary>Records what an administrator said this file is, and lets it be tried again.</summary>
    public void ChooseUnits(ChosenUnits chosen)
    {
        if (IsSettled)
        {
            throw new InvalidOperationException($"File {Seq} of job {ImportJobId} is already in the library.");
        }

        ResolveUnits(chosen.UnitIds, chosen.SeasonNumber, chosen.EpisodeNumbers);
        UnitsChosenByHand = true;
        Reopen();
    }

    /// <summary>Attaches the recoverable operation planned for this file and the path it targets.</summary>
    public void AttachOperation(int operationSeq, string targetPath)
    {
        OperationSeq = operationSeq;
        TargetPath = Text.Truncate(targetPath, PathMaxLength);
    }

    /// <summary>Forgets an operation that is not kept on record (see <c>ImportJob.ForgetRepeatedAttempt</c>).</summary>
    internal void DetachOperation() => OperationSeq = null;

    /// <summary>Planned → Operated: the hardlink landed and verified at <paramref name="targetPath"/>.</summary>
    /// <param name="writtenAt">See <see cref="LandedContentWrittenAt"/>.</param>
    public void MarkOperated(string targetPath, DateTimeOffset? writtenAt = null)
    {
        Require(ImportFileMatchState.Planned, ImportFileMatchState.Operated);
        TargetPath = Text.Truncate(targetPath, PathMaxLength);
        Reason = null;
        ReasonCode = null;
        LandedContentWrittenAt = writtenAt?.ToUniversalTime();
        State = ImportFileMatchState.Operated;
    }

    /// <summary>Notes when a file landed that has just been written down as landed.</summary>
    internal void RecordLanding(DateTimeOffset now) => LandedAt ??= now;

    /// <summary>
    /// Planned → AlreadyRegistered: the library already holds this very content, at
    /// <paramref name="targetPath"/>, as <paramref name="assetId"/>. Nothing is landed.
    /// </summary>
    public void MarkAlreadyRegistered(Guid assetId, string? targetPath)
    {
        Require(ImportFileMatchState.Planned, ImportFileMatchState.AlreadyRegistered);
        DuplicateOfAssetId = assetId;
        TargetPath = Text.Truncate(targetPath, PathMaxLength);
        Reason = null;
        ReasonCode = null;
        State = ImportFileMatchState.AlreadyRegistered;
    }

    /// <summary>Operated → Probed: what the analysis said about the file is on record.</summary>
    public void MarkProbed(MediaInfo mediaInfo)
    {
        Require(ImportFileMatchState.Operated, ImportFileMatchState.Probed);
        MediaInfoJson = MediaInfoSerializer.ToJson(mediaInfo);
        State = ImportFileMatchState.Probed;
    }

    /// <summary>Probed → Registered: the asset was announced under the id minted at match time.</summary>
    public void MarkRegistered()
    {
        Require(ImportFileMatchState.Probed, ImportFileMatchState.Registered);
        State = ImportFileMatchState.Registered;
    }

    /// <summary>Planned → Failed: this file was not landed, for <paramref name="reason"/>. Reopenable.</summary>
    /// <param name="code">The stable name of the reason, one of <see cref="ImportReasons"/>.</param>
    public void MarkFailed(string reason, string? code = null)
    {
        Require(ImportFileMatchState.Planned, ImportFileMatchState.Failed);
        Reason = Text.Truncate(reason, ReasonMaxLength);
        ReasonCode = Text.Truncate(code, ImportJob.ReasonCodeMaxLength);
        State = ImportFileMatchState.Failed;
    }

    /// <summary>Planned → Unresolved: the file maps to no catalog unit inside the requested scope.</summary>
    public void MarkUnresolved(string reason)
    {
        Require(ImportFileMatchState.Planned, ImportFileMatchState.Unresolved);
        Reason = Text.Truncate(reason, ReasonMaxLength);
        ReasonCode = ImportReasons.NothingMatched;
        State = ImportFileMatchState.Unresolved;
    }

    /// <summary>
    /// Returns a failed or unresolved file to <see cref="ImportFileMatchState.Planned"/> so a re-drive
    /// retries it. A landed file is never reopened — that is what stops a retry re-linking the set.
    /// </summary>
    public bool Reopen()
    {
        if (State is not (ImportFileMatchState.Failed or ImportFileMatchState.Unresolved))
        {
            return false;
        }

        State = ImportFileMatchState.Planned;
        OperationSeq = null;
        return true;
    }

    private void Require(ImportFileMatchState from, ImportFileMatchState to)
    {
        if (State != from)
        {
            throw new InvalidOperationException(
                $"Illegal file-match transition {State}→{to} (expected from {from}) for job {ImportJobId} file {Seq}.");
        }
    }
}
