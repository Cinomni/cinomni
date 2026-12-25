using Cinomni.Import.Contracts;
using Cinomni.Import.Files;

namespace Cinomni.Import.Persistence;

/// <summary>
/// A single recoverable file operation within an import job.
/// It is planned before it touches disk and only marked <see cref="FileOperationState.Verified"/>
/// once its result is confirmed (size compared), so a crash mid-import can resume from the last
/// confirmed step without re-duplicating. A failed verify rolls the operation back. Keyed by
/// <c>(ImportJobId, Seq)</c> like the other append-only children.
/// </summary>
public sealed class FileOperation
{
    private const int PathMaxLength = 2048;

    public Guid ImportJobId { get; init; }

    /// <summary>Ordinal within the job (a season-pack would plan several; a movie plans one).</summary>
    public int Seq { get; init; }

    /// <summary>
    /// What was done to the file. Planned as the intent and then corrected to the outcome by
    /// <see cref="RecordPerformed"/>, because a hardlink the platform refuses becomes a copy and the
    /// household's record of what happened to its file must say which one it got.
    /// </summary>
    public FileOperationType Type { get; private set; }

    public required string FromPath { get; init; }

    public string ToPath { get; private set; } = string.Empty;

    public FileOperationState State { get; private set; } = FileOperationState.Planned;

    public bool Verified { get; private set; }

    /// <summary>
    /// When a file goes to the recycle folder, which is when it starts to age there. Null for any other
    /// operation, and for one an earlier version wrote.
    /// </summary>
    public DateTimeOffset? RecycledAt { get; private set; }

    /// <summary>
    /// The content of a file that goes to the recycle folder. By it the file is known again when somebody takes
    /// it out and puts it back in the library, under whatever name. Null like <see cref="RecycledAt"/>.
    /// </summary>
    public string? Fingerprint { get; private set; }

    /// <summary>When that content had been written.</summary>
    public DateTimeOffset? ContentWrittenAt { get; private set; }

    /// <summary>A move to the recycle folder that is made now, and not when its import was opened.</summary>
    public static FileOperation PlanRecycling(
        Guid importJobId, int seq, string fromPath, string toPath, FileContent content, DateTimeOffset now) =>
        new()
        {
            ImportJobId = importJobId,
            Seq = seq,
            Type = FileOperationType.Recycle,
            FromPath = Text.Truncate(fromPath, PathMaxLength)!,
            ToPath = Text.Truncate(toPath, PathMaxLength)!,
            RecycledAt = now.ToUniversalTime(),
            Fingerprint = content.Fingerprint,
            ContentWrittenAt = content.WrittenAt.ToUniversalTime(),
        };

    /// <summary>
    /// Plans a move to the recycle folder again that was never made. The file starts to age there when it gets
    /// there, and not when somebody first tried.
    /// </summary>
    public void PlanRecyclingAgain(string toPath, FileContent content, DateTimeOffset now)
    {
        if (Type is not FileOperationType.Recycle || Verified)
        {
            throw new InvalidOperationException($"Operation {Seq} of job {ImportJobId} is not a recycling that is still to be made.");
        }

        ToPath = Text.Truncate(toPath, PathMaxLength)!;
        RecycledAt = now.ToUniversalTime();
        Fingerprint = content.Fingerprint;
        ContentWrittenAt = content.WrittenAt.ToUniversalTime();
        State = FileOperationState.Planned;
    }

    public static FileOperation Plan(Guid importJobId, int seq, FileOperationType type, string fromPath, string toPath) =>
        new()
        {
            ImportJobId = importJobId,
            Seq = seq,
            Type = type,
            FromPath = Text.Truncate(fromPath, PathMaxLength)!,
            ToPath = Text.Truncate(toPath, PathMaxLength)!,
            State = FileOperationState.Planned,
        };

    public void MarkExecuting() => State = FileOperationState.Executing;

    /// <summary>
    /// Records the operation the filesystem actually carried out. Called before the result is verified,
    /// so even a rolled-back attempt leaves a trail that says what was tried. Nothing is persisted until
    /// the drive's unit of work, so this corrects the plan rather than rewriting a committed row.
    /// </summary>
    public void RecordPerformed(FileOperationType performed) => Type = performed;

    /// <summary>Confirms the operation landed and its result was verified on disk.</summary>
    public void MarkVerified()
    {
        State = FileOperationState.Verified;
        Verified = true;
    }

    public void MarkFailed() => State = FileOperationState.Failed;

    public void MarkRolledBack()
    {
        State = FileOperationState.RolledBack;
        Verified = false;
    }
}
