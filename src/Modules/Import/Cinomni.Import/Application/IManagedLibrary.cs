using Cinomni.Kernel.Failures;

namespace Cinomni.Import.Application;

/// <summary>
/// Whether Cinomni may write to the library it is configured with. Everything that would create, move or
/// delete a file there asks right before it does: the configuration is only a path somebody typed, and it can
/// name a folder that was adopted, which is never written to.
/// </summary>
public interface IManagedLibrary
{
    /// <summary>
    /// What keeps the configured library from being written to, or null when nothing does. The reason names
    /// what to do and carries no path. It lasts until somebody corrects it; asking again is all it takes to
    /// notice that they did.
    /// </summary>
    Task<Failure?> FindProblemAsync(CancellationToken cancellationToken = default);
}
