using Cinomni.Import.Contracts;

namespace Cinomni.Subtitles.Tests;

/// <summary>The library folders, as Import knows them: one that a test adopts when it wants to.</summary>
internal sealed class AdoptedFolders : IAdoptedFiles
{
    public string? Folder { get; set; }

    public bool IsLibraryAway { get; set; }

    public Task<bool> IsProtectedAsync(string fullPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(Folder is not null && Path.GetDirectoryName(fullPath) == Folder);

    public Task<bool> IsLibraryInPlaceAsync(CancellationToken cancellationToken = default) => Task.FromResult(!IsLibraryAway);
}
