using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>
/// What an import is about to do to one file of the library, written down before it does it. An import saves
/// its own record when it is through, so one that was cut short leaves nothing else that says which files of
/// the library it had put there or had set aside. It goes when that record is saved.
/// <para>
/// It proves nothing by itself: a file is only taken for the one it speaks of when it also is that content,
/// written at that time.
/// </para>
/// </summary>
public sealed class OperationUnderWay
{
    public Guid Id { get; init; } = Uuid7.New();

    public Guid ImportJobId { get; init; }

    /// <summary>A landing, whichever way it is carried out in the end, or a move to the recycle folder.</summary>
    public FileOperationType Type { get; init; }

    public required string FromPath { get; init; }

    public required string ToPath { get; init; }

    /// <summary>The content of the file that lands or is moved.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>When that content had been written. Landing it and moving it keep that time.</summary>
    public DateTimeOffset ContentWrittenAt { get; init; }

    /// <summary>When it was about to happen. For a file that is set aside, the time it ages from.</summary>
    public DateTimeOffset StartedAt { get; init; }
}
