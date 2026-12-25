using System.Security.Cryptography;
using System.Text;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>
/// One media file of a library folder: what the disk says about it, what Cinomni thinks it is, and what
/// became of it. The row is the file's identity across scans, so it survives a rename and a change of
/// content, and everything an administrator decided about the file lives here and nowhere else.
/// <para>
/// <see cref="AssetId"/> is minted with the row and never changes on its own. Two rows only ever trade
/// it, when another copy takes over an asset: the asset is what people's progress hangs on, and it has to
/// outlive the particular file behind it.
/// </para>
/// </summary>
public sealed class LibraryFile
{
    public const int PathMaxLength = 4096;
    public const int TitleMaxLength = 500;
    public const int ReasonMaxLength = 80;
    public const int DetailMaxLength = 500;
    public const int EditionMaxLength = 100;
    public const int FingerprintMaxLength = 128;
    public const int IdentityMaxLength = 64;
    public const int ProviderMaxLength = 40;
    public const int ExternalIdMaxLength = 100;

    /// <summary>
    /// Every legal change of state, in one place. A state missing from its own list may still be
    /// "entered" again, which only rewrites its reason.
    /// </summary>
    private static readonly Dictionary<LibraryFileState, LibraryFileState[]> Transitions = new()
    {
        [LibraryFileState.Matched] =
        [
            LibraryFileState.NeedsReview, LibraryFileState.Adopting, LibraryFileState.Registered, LibraryFileState.Duplicate,
            LibraryFileState.Ignored, LibraryFileState.Missing, LibraryFileState.Failed,
        ],
        [LibraryFileState.NeedsReview] =
        [
            LibraryFileState.Matched, LibraryFileState.Adopting, LibraryFileState.Registered, LibraryFileState.Duplicate,
            LibraryFileState.Ignored, LibraryFileState.Missing, LibraryFileState.Failed,
        ],
        [LibraryFileState.Adopting] =
        [
            LibraryFileState.Registered, LibraryFileState.NeedsReview, LibraryFileState.Duplicate, LibraryFileState.Ignored,
            LibraryFileState.Missing, LibraryFileState.Failed,
        ],
        // Back to adopting is a correction: the file is in the library as the wrong thing.
        [LibraryFileState.Registered] =
        [
            LibraryFileState.Missing, LibraryFileState.Duplicate, LibraryFileState.Ignored, LibraryFileState.Adopting,
        ],
        [LibraryFileState.Duplicate] =
        [
            LibraryFileState.Matched, LibraryFileState.NeedsReview, LibraryFileState.Adopting, LibraryFileState.Registered,
            LibraryFileState.Ignored, LibraryFileState.Missing, LibraryFileState.Failed,
        ],
        [LibraryFileState.Ignored] =
        [
            LibraryFileState.Matched, LibraryFileState.NeedsReview, LibraryFileState.Duplicate, LibraryFileState.Failed,
            LibraryFileState.Missing,
            // An import landed another file under the name of the one that was left out.
            LibraryFileState.Registered,
        ],
        // It returns to whatever it was, or to what its content now says it is.
        [LibraryFileState.Missing] =
        [
            LibraryFileState.Matched, LibraryFileState.NeedsReview, LibraryFileState.Registered, LibraryFileState.Duplicate,
            LibraryFileState.Ignored, LibraryFileState.Failed,
        ],
        [LibraryFileState.Failed] =
        [
            LibraryFileState.Matched, LibraryFileState.NeedsReview, LibraryFileState.Duplicate, LibraryFileState.Registered,
            LibraryFileState.Ignored, LibraryFileState.Missing,
        ],
    };

    public Guid Id { get; init; }

    public Guid RootId { get; init; }

    /// <summary>Path below the folder, as the disk spells it.</summary>
    public string RelativePath { get; private set; } = string.Empty;

    /// <summary>
    /// What makes the path unique within its folder. A hash rather than the path: a path can be longer
    /// than an index entry may be, and one hostile name must not be able to stop a scan.
    /// </summary>
    public string PathKey { get; private set; } = string.Empty;

    // -- what the disk said -----------------------------------------------------------------------

    public long Size { get; private set; }

    public DateTimeOffset ModifiedAt { get; private set; }

    public string? Fingerprint { get; private set; }

    /// <summary>Device and inode: what tells a second name of a file from a second file.</summary>
    public string? Identity { get; private set; }

    /// <summary>Serialized <see cref="Contracts.MediaInfo"/> (jsonb).</summary>
    public string? MediaInfoJson { get; private set; }

    // -- what its name said -----------------------------------------------------------------------

    public LibraryFileKind Kind { get; private set; } = LibraryFileKind.Movie;

    public string? ParsedTitle { get; private set; }

    public int? ParsedYear { get; private set; }

    /// <summary>The title reduced to what two spellings of it share; files of one title are grouped by it.</summary>
    public string? TitleKey { get; private set; }

    public string? Edition { get; private set; }

    /// <summary>Serialized <see cref="ReleaseQualityInfo"/> (jsonb).</summary>
    public string? QualityJson { get; private set; }

    public int? SeasonNumber { get; private set; }

    public int[] EpisodeNumbers { get; private set; } = [];

    public int[] AbsoluteNumbers { get; private set; } = [];

    public DateOnly? AirDate { get; private set; }

    // -- what it is believed to be ----------------------------------------------------------------

    public LibraryMatchSource MatchSource { get; private set; }

    public LibraryMatchConfidence Confidence { get; private set; }

    /// <summary>An administrator decided this identification; no scan ever changes it.</summary>
    public bool MatchLocked { get; private set; }

    public string? MatchProvider { get; private set; }

    public string? MatchExternalId { get; private set; }

    public string? MatchTitle { get; private set; }

    public int? MatchYear { get; private set; }

    /// <summary>The catalogue work, once there is one (inter-schema reference, no physical FK).</summary>
    public Guid? WorkId { get; private set; }

    /// <summary>
    /// The title that was removed and left the file behind, for as long as nothing else is known of it. Null
    /// on a row an earlier version wrote, which says nothing about whose it was.
    /// </summary>
    public Guid? LetGoByWorkId { get; private set; }

    public Guid[] UnitIds { get; private set; } = [];

    /// <summary>Serialized list of <see cref="LibraryCandidate"/> (jsonb): what a person may choose from.</summary>
    public string? CandidatesJson { get; private set; }

    // -- what became of it ------------------------------------------------------------------------

    public LibraryFileState State { get; private set; }

    /// <summary>What a missing file was before it went, so it can be that again when it returns.</summary>
    public LibraryFileState? ReturnsTo { get; private set; }

    public string? Reason { get; private set; }

    public string? Detail { get; private set; }

    public LibraryDuplicateKind? DuplicateKind { get; private set; }

    /// <summary>The file this one is a copy of, when that file is one of a library folder.</summary>
    public Guid? DuplicateOfId { get; private set; }

    public Guid AssetId { get; private set; }

    /// <summary>How many times something happened to the file behind <see cref="AssetId"/>. It travels with it.</summary>
    public int AssetRevision { get; private set; }

    public LibraryFileOrigin Origin { get; private set; } = LibraryFileOrigin.Adopted;

    /// <summary>The administrator asked for this copy to replace the one the library plays.</summary>
    public bool TakesOver { get; private set; }

    /// <summary>How many times adopting it has been tried without its episodes existing yet.</summary>
    public int Attempts { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    public DateTimeOffset FirstSeenAt { get; init; }

    /// <summary>
    /// When a scan last had something to write about the file. A scan that finds it unchanged writes
    /// nothing, so for a file that is present the last completed scan is the later answer.
    /// </summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    public DateTimeOffset? MissingSince { get; private set; }

    /// <summary>Bumped by every change, so a scan and an administrator cannot overwrite each other.</summary>
    public int Version { get; private set; }

    public MediaInfo? ReadMediaInfo() => MediaInfoSerializer.FromJson(MediaInfoJson);

    public static LibraryFile Create(Guid rootId, string relativePath, LibraryFileState state, DateTimeOffset now)
    {
        var file = new LibraryFile
        {
            Id = Uuid7.New(),
            RootId = rootId,
            AssetId = Uuid7.New(),
            State = state,
            FirstSeenAt = now,
            LastSeenAt = now,
        };
        file.MoveTo(relativePath);
        file.Version = 0;
        return file;
    }

    public static string KeyOf(string relativePath) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relativePath)));

    public static bool CanMove(LibraryFileState from, LibraryFileState to) =>
        from == to || Transitions[from].Contains(to);

    public bool CanBecome(LibraryFileState state) => CanMove(State, state);

    /// <summary>
    /// Whether this is a file that Cinomni imported and that is the title's: it plays for it, is a copy of it,
    /// or was left behind when it was removed. One that somebody gave to another title or left out is not,
    /// whichever title it was imported for.
    /// </summary>
    public bool IsImportOf(Guid workId) =>
        Origin == LibraryFileOrigin.Imported
        && ((ReturnsTo ?? State) == LibraryFileState.Ignored ? LetGoByWorkId : WorkId) == workId;

    // -- recording what a scan saw ----------------------------------------------------------------

    public void MoveTo(string relativePath)
    {
        RelativePath = relativePath;
        PathKey = KeyOf(relativePath);
        Version++;
    }

    public void Observe(long size, DateTimeOffset modifiedAt, string? fingerprint, string? identity, DateTimeOffset now)
    {
        Size = size;
        ModifiedAt = modifiedAt;
        Fingerprint = Text.Truncate(fingerprint, FingerprintMaxLength) ?? Fingerprint;
        Identity = Text.Truncate(identity, IdentityMaxLength);
        LastSeenAt = now;
        Version++;
    }

    /// <summary>The filesystem was mounted again under another device number; the file is the same one.</summary>
    public void Renumber(string? identity)
    {
        Identity = Text.Truncate(identity, IdentityMaxLength);
        Version++;
    }

    public void RecordMedia(MediaInfo mediaInfo)
    {
        MediaInfoJson = MediaInfoSerializer.ToJson(mediaInfo);
        Version++;
    }

    public void RecordName(LibraryNameReading name)
    {
        ParsedTitle = Text.Truncate(name.Title, TitleMaxLength);
        ParsedYear = name.Year;
        TitleKey = Text.Truncate(name.TitleKey, TitleMaxLength);
        Edition = Text.Truncate(name.Edition, EditionMaxLength);
        QualityJson = LibraryJson.Write(name.Quality);
        if (!MatchLocked)
        {
            Kind = name.Kind;
            SeasonNumber = name.Season;
            EpisodeNumbers = [.. name.Episodes];
            AbsoluteNumbers = [.. name.Absolutes];
            AirDate = name.AirDate;
        }

        Version++;
    }

    public ReleaseQualityInfo? ReadQuality() => LibraryJson.Read<ReleaseQualityInfo>(QualityJson);

    public IReadOnlyList<LibraryCandidate> ReadCandidates() =>
        LibraryJson.Read<List<LibraryCandidate>>(CandidatesJson) ?? [];

    // -- identification ---------------------------------------------------------------------------

    /// <summary>
    /// Records what a scan believes the file is. A locked identification is never touched, whatever a
    /// scan finds out later.
    /// </summary>
    public void Propose(LibraryMatch match)
    {
        if (MatchLocked)
        {
            return;
        }

        MatchSource = match.Source;
        Confidence = match.Confidence;
        ApplyTarget(match.Target);
        CandidatesJson = match.Candidates.Count == 0 ? null : LibraryJson.Write(match.Candidates);
        Version++;
    }

    /// <summary>An administrator says what the file is. Later scans leave it alone.</summary>
    public void Assign(LibraryTarget target, int? season, IReadOnlyList<int> episodes)
    {
        MatchSource = LibraryMatchSource.Administrator;
        Confidence = LibraryMatchConfidence.High;
        MatchLocked = true;
        ApplyTarget(target);
        Kind = target.Kind;
        SeasonNumber = target.Kind == LibraryFileKind.Series ? season : null;
        EpisodeNumbers = target.Kind == LibraryFileKind.Series ? [.. episodes] : [];
        AbsoluteNumbers = [];
        AirDate = null;
        Version++;
    }

    /// <summary>
    /// An administrator says it is what it was already taken for: nothing about the file changes, and no
    /// later scan may think otherwise.
    /// </summary>
    public void Confirm()
    {
        MatchSource = LibraryMatchSource.Administrator;
        Confidence = LibraryMatchConfidence.High;
        MatchLocked = true;
        Version++;
    }

    /// <summary>Forgets an administrator's choice, so that the next identification starts from the name.</summary>
    public void Unlock()
    {
        MatchLocked = false;
        Version++;
    }

    public void LinkWork(Guid workId)
    {
        WorkId = workId;
        Version++;
    }

    private void ApplyTarget(LibraryTarget? target)
    {
        MatchProvider = Text.Truncate(target?.Provider, ProviderMaxLength);
        MatchExternalId = Text.Truncate(target?.ExternalId, ExternalIdMaxLength);
        MatchTitle = Text.Truncate(target?.Title, TitleMaxLength);
        MatchYear = target?.Year;
        WorkId = target?.WorkId;
        UnitIds = [];
    }

    /// <summary>
    /// Says whose file it is: Cinomni's, because an import put it there, or somebody else's. It changes when
    /// another file takes the place of the one on record.
    /// </summary>
    public void RecordOrigin(LibraryFileOrigin origin)
    {
        Origin = origin;
        Version++;
    }

    // -- state ------------------------------------------------------------------------------------

    public void MarkMatched() => Enter(LibraryFileState.Matched);

    public void MarkNeedsReview(string reason, string? detail) => Enter(LibraryFileState.NeedsReview, reason, detail);

    public void MarkFailed(string reason, string? detail) => Enter(LibraryFileState.Failed, reason, detail);

    public void MarkIgnored(string reason, string? detail) => Enter(LibraryFileState.Ignored, reason, detail);

    public void MarkDuplicate(LibraryDuplicateKind kind, Guid? of, string reason, string? detail)
    {
        Enter(LibraryFileState.Duplicate, reason, detail);
        DuplicateKind = kind;
        DuplicateOfId = of;
    }

    /// <summary>Accepts the identification. The worker does the rest, now or once the episodes exist.</summary>
    public void Accept(bool takesOver, DateTimeOffset now)
    {
        // A file in the library as the wrong thing starts again as a new asset: the old one belonged to
        // another title, and so does the progress on it.
        if (State == LibraryFileState.Registered)
        {
            StartNewAsset();
        }

        Enter(LibraryFileState.Adopting);
        TakesOver = takesOver;
        Attempts = 0;
        NextAttemptAt = now;
    }

    public void PostponeAdoption(DateTimeOffset until, string reason, string? detail)
    {
        Enter(LibraryFileState.Adopting, reason, detail);
        Attempts++;
        NextAttemptAt = until;
    }

    /// <summary>The file is the one the library plays for <paramref name="unitIds"/>.</summary>
    public void Register(Guid workId, IReadOnlyList<Guid> unitIds)
    {
        Enter(LibraryFileState.Registered);
        WorkId = workId;
        UnitIds = [.. unitIds];
    }

    /// <summary>The library already plays this file: the asset, the work and the units are its to say.</summary>
    public void Recognise(
        Guid assetId,
        int assetRevision,
        Guid workId,
        IReadOnlyList<Guid> unitIds,
        LibraryFileOrigin origin,
        LibraryTarget? target)
    {
        if (target is not null)
        {
            ApplyTarget(target);
            Kind = target.Kind;
        }

        Register(workId, unitIds);
        BeBehind(assetId, assetRevision);
        Origin = origin;
        if (origin == LibraryFileOrigin.Imported)
        {
            MatchSource = LibraryMatchSource.Import;
            Confidence = LibraryMatchConfidence.High;
        }
    }

    /// <summary>
    /// Notes that the file the library plays can no longer be read as a video. It stays registered: a
    /// scan is no reason to take a title away from somebody, and playing it says what is wrong.
    /// </summary>
    public void FlagUnreadable(string reason, string? detail)
    {
        Enter(State, reason, detail);
    }

    /// <summary>Takes an asset over from the file that was behind it, which gets this row's own id in return.</summary>
    public void TakeAssetFrom(LibraryFile other)
    {
        (AssetId, other.AssetId) = (other.AssetId, AssetId);
        (AssetRevision, other.AssetRevision) = (other.AssetRevision, AssetRevision);
        Version++;
        other.Version++;
    }

    /// <summary>Leaves the asset it had to the title that had it, and the progress on it with it.</summary>
    public void StartNewAsset()
    {
        AssetId = Uuid7.New();
        AssetRevision = 0;
        Version++;
    }

    /// <summary>Continues an asset the library still holds and no row is behind.</summary>
    public void ContinueAsset(Guid assetId, int assetRevision)
    {
        BeBehind(assetId, assetRevision);
        Version++;
    }

    /// <summary>
    /// The events about an asset are counted for that asset. Of the same one the higher number counts; the
    /// number of another one says nothing, and would make whatever the library knows of this one look old.
    /// </summary>
    private void BeBehind(Guid assetId, int assetRevision)
    {
        AssetRevision = AssetId == assetId ? Math.Max(AssetRevision, assetRevision) : assetRevision;
        AssetId = assetId;
    }

    /// <summary>Counts one more event about the asset and returns the number that event carries.</summary>
    public int NextAssetRevision()
    {
        Version++;
        return ++AssetRevision;
    }

    public void MarkMissing(DateTimeOffset now)
    {
        var before = State;
        Enter(LibraryFileState.Missing, LibraryReasons.FileGone, null);
        ReturnsTo = before == LibraryFileState.Missing ? ReturnsTo : before;
        MissingSince ??= now;
    }

    /// <summary>
    /// The title it belonged to was removed from the library. If somebody lets it in again it is a new
    /// asset, because the old one was retired together with its title.
    /// </summary>
    public void LoseWork(string detail)
    {
        Enter(LibraryFileState.Ignored, LibraryReasons.WorkRemoved, detail);
        LetGoByWorkId = WorkId;
        StartNewAsset();
        UnlinkWork();
    }

    /// <summary>
    /// The title it belonged to was removed together with its files, and this one stays, because nothing on
    /// record proves that Cinomni put it there. It is the household's from then on, and theirs to delete.
    /// </summary>
    public void KeepWithoutProof(string detail)
    {
        Enter(LibraryFileState.Ignored, LibraryReasons.KeptWithoutProof, detail);
        Origin = LibraryFileOrigin.Adopted;
        StartNewAsset();
        UnlinkWork();
    }

    /// <summary>The work it was thought to be is not in the catalogue any more. What it is has not changed.</summary>
    public void UnlinkWork()
    {
        WorkId = null;
        UnitIds = [];
        Version++;
    }

    /// <summary>Another copy took its place while it was gone, so it comes back as an extra one.</summary>
    public void ReturnAsCopy()
    {
        ReturnsTo = LibraryFileState.Duplicate;
        Version++;
    }

    /// <summary>The file is back. Returns what it was before it went.</summary>
    public LibraryFileState EndAbsence()
    {
        MissingSince = null;
        var before = ReturnsTo ?? LibraryFileState.NeedsReview;
        ReturnsTo = null;
        Version++;
        return before;
    }

    private void Enter(LibraryFileState next, string? reason = null, string? detail = null)
    {
        if (!CanMove(State, next))
        {
            throw new InvalidOperationException($"A library file cannot go from {State} to {next}.");
        }

        State = next;
        Reason = Text.Truncate(reason, ReasonMaxLength);
        Detail = Text.Truncate(detail, DetailMaxLength);
        DuplicateKind = null;
        DuplicateOfId = null;
        TakesOver = false;
        NextAttemptAt = null;
        LetGoByWorkId = null;
        if (next != LibraryFileState.Missing)
        {
            MissingSince = null;
            ReturnsTo = null;
        }

        Version++;
    }
}
