using Cinomni.Kernel.Failures;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Why">What is wrong and what to do about it, without a path.</param>
/// <param name="Since">When this process noticed.</param>
public sealed record ManagedLibraryProblem(Failure Why, DateTimeOffset Since);

/// <summary>
/// The last answer about the configured library, for the screens that show it. Working it out follows links on
/// every library folder, and a page must not wait for a disk that has gone away.
/// </summary>
public sealed class ManagedLibraryStatus
{
    private readonly object _gate = new();
    private ManagedLibraryProblem? _problem;
    private bool _isKnown;

    /// <summary>
    /// False until the folders have been compared once. Whoever writes to the library only to see whether it
    /// can be written to waits for that.
    /// </summary>
    public bool IsKnown
    {
        get
        {
            lock (_gate)
            {
                return _isKnown;
            }
        }
    }

    /// <summary>What keeps the library from being written to, or null when nothing did when last asked.</summary>
    public ManagedLibraryProblem? Problem
    {
        get
        {
            lock (_gate)
            {
                return _problem;
            }
        }
    }

    /// <summary>Records an answer. True when it is not the one that was on record.</summary>
    internal bool Report(Failure? why, DateTimeOffset now)
    {
        lock (_gate)
        {
            _isKnown = true;
            if (_problem?.Why == why)
            {
                return false;
            }

            _problem = why is null ? null : new ManagedLibraryProblem(why, now);
            return true;
        }
    }
}
