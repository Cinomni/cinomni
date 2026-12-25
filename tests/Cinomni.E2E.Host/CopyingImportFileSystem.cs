using Cinomni.Import.Contracts;
using Cinomni.Import.Files;

namespace Cinomni.E2E.Host;

/// <summary>Whether imports must copy. Off by default; flipped by the control surface, in memory only.</summary>
internal sealed class CopySwitch
{
    private volatile bool _copyOnly;

    public bool CopyOnly => _copyOnly;

    public void Set(bool copyOnly) => _copyOnly = copyOnly;
}

/// <summary>
/// The real file system, except that it can be made to refuse hard links. The library and the downloads of
/// this host share one disk, so every import links and needs no room; with this on the import behaves as it
/// does when the two are on different disks, which is the case a full library disk matters for. The copy
/// asks the guard for room first and lands under a name of its own, as the real one does.
/// <para>
/// It can also be made to stand still right after a file has landed, before the import hears of it: an import
/// of several files is then certainly part of the way when the host goes away.
/// </para>
/// </summary>
internal sealed class CopyingImportFileSystem(LocalImportFileSystem inner, CopySwitch copies, StallSwitch landings) : IImportFileSystem
{
    public bool DirectoryExists(string path) => inner.DirectoryExists(path);

    public bool FileExists(string path) => inner.FileExists(path);

    public bool RootAccessible(string root) => inner.RootAccessible(root);

    public bool RootIsEmpty(string root) => inner.RootIsEmpty(root);

    public Guid? ReadLibraryMark(string root) => inner.ReadLibraryMark(root);

    public bool WriteLibraryMark(string root, Guid mark) => inner.WriteLibraryMark(root, mark);

    public long GetSize(string path) => inner.GetSize(path);

    public FileGlance? Glance(string path) => inner.Glance(path);

    public IReadOnlyList<ImportFileEntry> EnumerateFiles(string contentPath) => inner.EnumerateFiles(contentPath);

    public Task<string> ComputeFingerprintAsync(string path, CancellationToken cancellationToken = default) =>
        inner.ComputeFingerprintAsync(path, cancellationToken);

    public Task<bool> HasSameContentAsync(string first, string second, CancellationToken cancellationToken = default) =>
        inner.HasSameContentAsync(first, second, cancellationToken);

    public Task EnsureDirectoryAsync(string directory, CancellationToken cancellationToken = default) =>
        inner.EnsureDirectoryAsync(directory, cancellationToken);

    public async Task<FileOperationType> HardlinkOrCopyAsync(
        string fromPath,
        string toPath,
        Func<long, bool>? hasRoomForCopy = null,
        bool mustBeNew = false,
        CancellationToken cancellationToken = default)
    {
        var performed = await LandAsync(fromPath, toPath, hasRoomForCopy, mustBeNew, cancellationToken);
        if (landings.Stalled)
        {
            await landings.HoldWhileStalledAsync(cancellationToken);
        }

        return performed;
    }

    private Task<FileOperationType> LandAsync(
        string fromPath, string toPath, Func<long, bool>? hasRoomForCopy, bool mustBeNew, CancellationToken cancellationToken)
    {
        if (!copies.CopyOnly || File.Exists(toPath))
        {
            return inner.HardlinkOrCopyAsync(fromPath, toPath, hasRoomForCopy, mustBeNew, cancellationToken);
        }

        if (hasRoomForCopy?.Invoke(new FileInfo(fromPath).Length) == false)
        {
            throw new LibraryFullException();
        }

        var partial = Path.Combine(Path.GetDirectoryName(toPath)!, $".e2e-{Guid.NewGuid():N}.unfinished");
        File.Copy(fromPath, partial, overwrite: false);
        File.Move(partial, toPath, overwrite: false);
        return Task.FromResult(FileOperationType.Copy);
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(path, cancellationToken);

    public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) =>
        inner.MoveAsync(fromPath, toPath, cancellationToken);
}
