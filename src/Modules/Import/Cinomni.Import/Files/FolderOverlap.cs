using Cinomni.Operations.Backup;

namespace Cinomni.Import.Files;

/// <summary>
/// Whether two folders share anything on the disk. The one answer to it: adopting a folder, writing to the
/// library and protecting an adopted file all ask here, so that they cannot disagree about a path.
/// <para>
/// Each path is judged twice, as it is written and as it really resolves, links at any level included. A
/// folder on a disk that is not mounted resolves to nothing; the path as it is written still names it.
/// </para>
/// </summary>
internal static class FolderOverlap
{
    /// <summary>Whether they are the same folder, or either one holds the other.</summary>
    public static bool Between(string one, string other) => Contains(one, other) || Contains(other, one);

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies anywhere inside it.</summary>
    public static bool Contains(string folder, string path) =>
        !string.IsNullOrWhiteSpace(folder) && !string.IsNullOrWhiteSpace(path)
        && (BackupRoot.Contains(folder, path) || BackupRoot.Contains(Resolve(folder), Resolve(path)));

    private static string Resolve(string path) => PathGuard.RealPath(Path.GetFullPath(path)) ?? path;
}
