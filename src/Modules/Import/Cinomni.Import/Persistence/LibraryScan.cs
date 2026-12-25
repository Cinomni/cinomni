using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>
/// One pass over a library folder. The row is the whole of a scan's state: how far it got, what it
/// counted and whether it was asked to stop, so a restart carries on from <see cref="Cursor"/> with
/// nothing read twice.
/// </summary>
public sealed class LibraryScan
{
    public const int ReasonMaxLength = 80;
    public const int DetailMaxLength = 500;

    /// <summary>How many times a scan may be picked up without finishing before it is given up on.</summary>
    public const int MaxAttempts = 10;

    public Guid Id { get; init; }

    public Guid RootId { get; init; }

    public LibraryScanTrigger Trigger { get; init; }

    public LibraryScanState State { get; private set; } = LibraryScanState.Queued;

    public LibraryScanPhase Phase { get; private set; } = LibraryScanPhase.Waiting;

    /// <summary>The last path whose result was saved, in walk order. Null before the first batch.</summary>
    public string? Cursor { get; private set; }

    /// <summary>
    /// The administrator already said that a large disappearance is real, so this scan marks the files
    /// missing without stopping to ask.
    /// </summary>
    public bool MissingConfirmed { get; init; }

    /// <summary>
    /// Somebody asked it to stop. Written by the request on its own, never through this entity: the
    /// worker holds the row while it runs and only reads this column.
    /// </summary>
    public bool CancelRequested { get; private set; }

    /// <summary>When a worker took the scan; null while nobody has it.</summary>
    public DateTimeOffset? ClaimedAt { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>How many files the last completed scan of the folder saw: what progress is measured against.</summary>
    public int? Expected { get; init; }

    /// <summary>Media files found, whatever became of them.</summary>
    public int Seen { get; private set; }

    public int New { get; private set; }

    public int Changed { get; private set; }

    /// <summary>Files found somewhere else in the folder than last time.</summary>
    public int Moved { get; private set; }

    public int Unchanged { get; private set; }

    public int Matched { get; private set; }

    public int NeedsReview { get; private set; }

    public int Duplicates { get; private set; }

    /// <summary>Samples, extras, partial and other files that are not media to keep.</summary>
    public int Skipped { get; private set; }

    /// <summary>Links: a second name of a file already counted, or one that leads out of the folder.</summary>
    public int Links { get; private set; }

    public int Missing { get; private set; }

    public int Failed { get; private set; }

    /// <summary>Files accepted by this scan itself, in a folder that adopts automatically.</summary>
    public int Adopted { get; private set; }

    /// <summary>
    /// Files that are gone and were not marked, because so many went at once that a person has to say
    /// it is true. Zero when there is nothing to confirm.
    /// </summary>
    public int MissingUnconfirmed { get; private set; }

    /// <summary>Machine-readable reason a scan failed, or asks for something.</summary>
    public string? Reason { get; private set; }

    public string? Detail { get; private set; }

    /// <summary>The account that asked; null for a scheduled scan.</summary>
    public Guid? RequestedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public bool IsActive => State is LibraryScanState.Queued or LibraryScanState.Running;

    public static LibraryScan Request(
        Guid rootId,
        LibraryScanTrigger trigger,
        Guid? requestedBy,
        int? expected,
        bool missingConfirmed,
        DateTimeOffset now) => new()
        {
            Id = Uuid7.New(),
            RootId = rootId,
            Trigger = trigger,
            RequestedBy = requestedBy,
            Expected = expected,
            MissingConfirmed = missingConfirmed,
            CreatedAt = now,
        };

    public void Begin(DateTimeOffset now)
    {
        Require(IsActive, "begin");
        State = LibraryScanState.Running;
        StartedAt ??= now;
        if (Phase == LibraryScanPhase.Waiting)
        {
            Phase = LibraryScanPhase.Reading;
        }
    }

    /// <summary>Records a batch of the walk: what it counted and the last path it covered.</summary>
    public void Advance(ScanTally tally, string? cursor)
    {
        Require(State == LibraryScanState.Running, "advance");
        Seen += tally.Seen;
        New += tally.New;
        Changed += tally.Changed;
        Moved += tally.Moved;
        Unchanged += tally.Unchanged;
        Matched += tally.Matched;
        NeedsReview += tally.NeedsReview;
        Duplicates += tally.Duplicates;
        Skipped += tally.Skipped;
        Links += tally.Links;
        Failed += tally.Failed;
        Missing += tally.Missing;
        Adopted += tally.Adopted;
        Cursor = cursor ?? Cursor;
    }

    public void BeginReconciling()
    {
        Require(State == LibraryScanState.Running, "reconcile");
        Phase = LibraryScanPhase.Reconciling;
    }

    /// <summary>Something worth saying about a scan that otherwise goes well.</summary>
    public void Remark(string reason, string detail)
    {
        Reason = Text.Truncate(reason, ReasonMaxLength);
        Detail = Text.Truncate(detail, DetailMaxLength);
    }

    /// <summary>Too many files are gone at once: nothing is marked until somebody confirms it.</summary>
    public void AskAboutMissing(int gone, string detail)
    {
        MissingUnconfirmed = gone;
        Reason = LibraryReasons.MissingNeedsConfirmation;
        Detail = Text.Truncate(detail, DetailMaxLength);
    }

    public void Complete(DateTimeOffset now) => Finish(LibraryScanState.Completed, now);

    public void Cancel(DateTimeOffset now) => Finish(LibraryScanState.Cancelled, now);

    public void Fail(string reason, string detail, DateTimeOffset now)
    {
        Reason = Text.Truncate(reason, ReasonMaxLength);
        Detail = Text.Truncate(detail, DetailMaxLength);
        Finish(LibraryScanState.Failed, now);
    }

    private void Finish(LibraryScanState state, DateTimeOffset now)
    {
        Require(IsActive, "finish");
        State = state;
        Phase = LibraryScanPhase.Done;
        FinishedAt = now;
        ClaimedAt = null;
    }

    private void Require(bool allowed, string action)
    {
        if (!allowed)
        {
            throw new InvalidOperationException($"A {State} scan cannot {action}.");
        }
    }
}

/// <summary>What one batch of a scan counted.</summary>
public sealed class ScanTally
{
    private readonly Dictionary<LibrarySkipReason, SkippedNames> _leftOut = [];

    /// <summary>What was left out, by reason: every entry counted, and the first names of each.</summary>
    public IReadOnlyDictionary<LibrarySkipReason, SkippedNames> LeftOut => _leftOut;

    public int Seen { get; set; }

    public int New { get; set; }

    public int Changed { get; set; }

    public int Moved { get; set; }

    public int Unchanged { get; set; }

    public int Matched { get; set; }

    public int NeedsReview { get; set; }

    public int Duplicates { get; set; }

    public int Skipped { get; private set; }

    public int Links { get; private set; }

    public int Failed { get; set; }

    public int Missing { get; set; }

    public int Adopted { get; set; }

    public void LeaveOut(LibrarySkipReason reason, string relativePath)
    {
        if (reason is LibrarySkipReason.Link or LibrarySkipReason.OtherName)
        {
            Links++;
        }
        else
        {
            Skipped++;
        }

        if (!_leftOut.TryGetValue(reason, out var names))
        {
            _leftOut[reason] = names = new SkippedNames();
        }

        names.Add(relativePath);
    }

    /// <summary>What the walk counted, to add a batch to: the batch may be tried more than once.</summary>
    public ScanTally Copy()
    {
        var copy = new ScanTally { Skipped = Skipped, Links = Links };
        foreach (var (reason, names) in _leftOut)
        {
            copy._leftOut[reason] = names.Copy();
        }

        return copy;
    }
}
