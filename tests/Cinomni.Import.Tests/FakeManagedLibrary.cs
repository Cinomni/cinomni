using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Failures;

namespace Cinomni.Import.Tests;

/// <summary>Says whether the library may be written to; it may, unless a test says otherwise.</summary>
internal sealed class FakeManagedLibrary(bool isConflicting = false, bool isAway = false) : IManagedLibrary
{
    public Task<Failure?> FindProblemAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(
            isConflicting ? new Failure("The library is somebody else's folder.", FailureClass.Environment, ImportReasons.LibraryConflict)
            : isAway ? new Failure("The library is not mounted.", FailureClass.Environment, ImportReasons.LibraryNotRecognised)
            : null);
}
