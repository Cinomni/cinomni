using System.Globalization;
using System.Text;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// The working files of one Usenet download, all inside its own folder in the staging area. Each is
/// written so that a process stopped at any moment leaves either the old record or the new one, never a
/// half: a part is fetched again, a file is assembled again, an extraction is started again.
/// </summary>
internal static class UsenetWorkspace
{
    public const string NzbFile = "release.nzb";

    /// <summary>The ids of the articles stored so far, one to a line. A last line without its end is not trusted.</summary>
    public const string ProgressFile = ".cinomni-usenet-done";

    /// <summary>The ids of articles the server said it does not have, one to a line: holes par2 is to fill.</summary>
    public const string MissingFile = ".cinomni-usenet-missing";

    /// <summary>The recovery volumes a verification asked for, and how many blocks it found missing first.</summary>
    public const string RecoveryFile = ".cinomni-usenet-recovery";

    /// <summary>The videos an extraction kept, one relative path to a line; written once they are all in place.</summary>
    public const string UnpackedFile = ".cinomni-usenet-unpacked";

    public const string OutageMarker = ".cinomni-usenet-down";
    public const string PartsFolder = ".parts";
    public const string UnpackFolder = ".cinomni-unpack";

    /// <summary>Where a repair runs: the release's files and nothing else, moved in for the run and back after it.</summary>
    public const string RepairFolder = ".cinomni-repair";

    /// <summary>
    /// The name a file is built under before it is renamed into place: hidden, so nothing that lists the
    /// release's files (par2's extra files, the unpacking) ever takes a half-built one for a whole one.
    /// </summary>
    public static string BuildingPath(string savePath, string name) => Path.Combine(savePath, "." + name + ".cinomni-building");

    public static string PartPath(string savePath, string name, int number)
    {
        var dir = Path.Combine(savePath, PartsFolder, name);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, number.ToString(CultureInfo.InvariantCulture));
    }

    public static HashSet<string> ReadLines(string savePath, string file)
    {
        var path = Path.Combine(savePath, file);
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        // Whatever follows the last line end was being written when the process stopped, so it is not trusted.
        var lines = File.ReadAllText(path).Split('\n');
        return lines[..^1].Where(line => line.Length > 0).ToHashSet(StringComparer.Ordinal);
    }

    public static Task AppendLineAsync(string savePath, string file, string line, CancellationToken cancellationToken) =>
        File.AppendAllTextAsync(Path.Combine(savePath, file), line + "\n", cancellationToken);

    /// <summary>The recovery volumes chosen so far, and the number of blocks the first verification found missing.</summary>
    public static (int? DamagedBlocks, HashSet<string> Volumes) ReadRecovery(string savePath)
    {
        var lines = ReadLines(savePath, RecoveryFile);
        int? damaged = null;
        var volumes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.StartsWith("damaged=", StringComparison.Ordinal)
                && int.TryParse(line["damaged=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var blocks))
            {
                damaged = blocks;
            }
            else
            {
                volumes.Add(line);
            }
        }

        return (damaged, volumes);
    }

    public static void WriteRecovery(string savePath, int damagedBlocks, IEnumerable<string> volumes)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"damaged={damagedBlocks}\n");
        foreach (var volume in volumes)
        {
            text.Append(volume).Append('\n');
        }

        WriteAtomically(Path.Combine(savePath, RecoveryFile), text.ToString());
    }

    public static void WriteUnpacked(string savePath, IEnumerable<string> relativePaths) =>
        WriteAtomically(Path.Combine(savePath, UnpackedFile), string.Concat(relativePaths.Select(path => path + "\n")));

    /// <summary>
    /// Builds one file from its parts, in segment order, skipping a part the server did not have: par2
    /// finds every block that did arrive wherever it ended up. Written beside the file and renamed over it,
    /// then the parts go. A file whose parts are already gone was assembled before and is left alone; one
    /// with no part at all is not created, which par2 reports as a missing file.
    /// </summary>
    public static async Task AssembleAsync(string savePath, NzbFile file, CancellationToken cancellationToken)
    {
        var parts = Path.Combine(savePath, PartsFolder, file.Name);
        if (!Directory.Exists(parts))
        {
            return;
        }

        var present = file.Segments
            .Select(segment => Path.Combine(parts, segment.Number.ToString(CultureInfo.InvariantCulture)))
            .Where(File.Exists)
            .ToList();
        var target = Path.Combine(savePath, file.Name);
        if (present.Count > 0)
        {
            var assembling = BuildingPath(savePath, file.Name);
            await using (var output = new FileStream(assembling, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                foreach (var part in present)
                {
                    await using var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                    await input.CopyToAsync(output, cancellationToken);
                }
            }

            File.Move(assembling, target, overwrite: true);
        }

        Directory.Delete(parts, recursive: true);
    }

    /// <summary>The size of every regular file in the folder, links and the working folders left out.</summary>
    public static long ContentBytes(string savePath, IEnumerable<string> names) =>
        names.Select(name => new FileInfo(Path.Combine(savePath, name)))
            .Where(info => info.Exists && info.LinkTarget is null)
            .Sum(info => info.Length);

    /// <summary>The free space where the download is, or null when the platform cannot say.</summary>
    public static long? FreeBytes(string savePath)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(savePath)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes everything in the download's folder except what is named, links included and never
    /// followed. Used once a download is settled: what is left is what Import is meant to see, or, for a
    /// failure, only the NZB.
    /// </summary>
    public static void KeepOnly(string savePath, IReadOnlySet<string> keepRelative)
    {
        if (!Directory.Exists(savePath))
        {
            return;
        }

        var root = Path.GetFullPath(savePath);
        var keep = keepRelative.Select(relative => Path.GetFullPath(Path.Combine(root, relative))).ToHashSet(StringComparer.Ordinal);
        Prune(new DirectoryInfo(root), keep);
    }

    /// <summary>True when the folder still holds something worth keeping.</summary>
    private static bool Prune(DirectoryInfo directory, HashSet<string> keep)
    {
        var kept = false;
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            var isLink = entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry is DirectoryInfo child && !isLink)
            {
                if (Prune(child, keep))
                {
                    kept = true;
                }
                else
                {
                    child.Delete(recursive: false);
                }

                continue;
            }

            if (!isLink && keep.Contains(entry.FullName))
            {
                kept = true;
                continue;
            }

            entry.Delete();
        }

        return kept;
    }

    private static void WriteAtomically(string path, string text)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text);
        File.Move(temporary, path, overwrite: true);
    }
}
