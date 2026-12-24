using Cinomni.Downloads.Engine;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Operations.Backup;
using Cinomni.Playback.Application;

namespace Cinomni.Host;

/// <summary>
/// Every folder the installation writes in and cleans up by itself, for Import to keep apart from the
/// folders an administrator adopts. The Host answers because no module knows the others' folders.
/// </summary>
internal sealed class LibraryReservedFolders(IServiceProvider services) : IReservedFolders
{
    public IReadOnlyList<ReservedFolder> List()
    {
        (string Purpose, string? Path)[] folders =
        [
            ("downloads", services.GetService<SidecarOptions>()?.StagingPath),
            ("downloads", services.GetService<ImportOptions>()?.StagingRoot),
            ("converted video", services.GetService<PlaybackOptions>()?.TranscodeRoot),
            ("prepared copies", services.GetService<PlaybackOptions>()?.PreparedRoot),
            ("backups", services.GetService<BackupOptions>()?.Root),
        ];
        return
        [
            .. folders
                .Where(folder => !string.IsNullOrWhiteSpace(folder.Path))
                .Select(folder => new ReservedFolder(folder.Purpose, folder.Path!))
                .Distinct(),
        ];
    }
}
