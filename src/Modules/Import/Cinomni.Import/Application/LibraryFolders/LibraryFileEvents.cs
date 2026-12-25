using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Messaging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Tells the rest of the platform what became of a library file. Always called inside the unit of work
/// that changes the row, so the two are saved together, and every event carries the asset's next revision,
/// which is what makes one that arrives late or twice harmless.
/// </summary>
public sealed class LibraryFileEvents(IEventBus eventBus)
{
    public Task AdoptedAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(
            new LibraryFileAdopted(
                file.AssetId,
                file.WorkId!.Value,
                file.UnitIds,
                root.FullPathOf(file.RelativePath),
                file.Size,
                file.ReadMediaInfo() ?? MediaInfo.Empty,
                file.NextAssetRevision(),
                file.SeasonNumber,
                file.EpisodeNumbers,
                file.ReadQuality(),
                file.Edition,
                file.Origin),
            cancellationToken);

    public Task ReplacedAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(
            new LibraryFileReplaced(
                file.AssetId,
                file.WorkId!.Value,
                file.UnitIds,
                root.FullPathOf(file.RelativePath),
                file.Size,
                file.ReadMediaInfo() ?? MediaInfo.Empty,
                file.NextAssetRevision(),
                file.ReadQuality(),
                file.Edition,
                file.Origin),
            cancellationToken);

    /// <summary>
    /// The file is the same and so is its place in the folder, and it is the folder that moved: everything
    /// known about the file still holds, and only the path of it, and of the subtitles beside it, is corrected.
    /// </summary>
    public Task RelocatedAsync(LibraryRoot root, LibraryFile file, string fromPath, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(
            new MediaFileRelocated(file.AssetId, fromPath, root.FullPathOf(file.RelativePath), file.NextAssetRevision()),
            cancellationToken);

    public Task MissingAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(
            new LibraryFileMissing(file.AssetId, file.WorkId!.Value, root.FullPathOf(file.RelativePath), file.NextAssetRevision()),
            cancellationToken);

    /// <summary>The asset leaves the library; nothing happens to the file.</summary>
    public Task ForgottenAsync(LibraryRoot root, LibraryFile file, CancellationToken cancellationToken) =>
        eventBus.PublishAsync(
            new LibraryFileForgotten(file.AssetId, file.WorkId!.Value, root.FullPathOf(file.RelativePath), file.NextAssetRevision()),
            cancellationToken);
}
