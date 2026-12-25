using Cinomni.Import.Contracts;

namespace Cinomni.Import.Tests;

/// <summary>Says which paths belong to somebody else; none, unless a test names them.</summary>
internal sealed class FakeAdoptedFiles(params string[] protectedPaths) : IAdoptedFiles
{
    public Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(protectedPaths.Contains(fullPath, StringComparer.Ordinal));
}
