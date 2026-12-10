using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Application;

/// <summary>One converted piece of a prepared copy's video, kept: its file name and how many seconds it holds.</summary>
public sealed record PreparedPiece(string Name, double Seconds);

/// <summary>
/// Owns the directories under <see cref="PlaybackOptions.PreparedRoot"/>, one per prepared copy, named by
/// the copy's id and never by anything else.
/// <para>
/// While a copy is made, FFmpeg writes a pass into <c>run/</c>, and the pieces a pass finished are moved up
/// beside the index of kept pieces (<c>pieces.txt</c>). A pass that is cut short — the host stopping, the
/// system stopping FFmpeg for memory — loses only the piece it was writing: the next pass carries on from
/// the end of the index. Once the whole picture is converted, the pieces are joined into
/// <c>copy.mp4</c> and removed.
/// </para>
/// <para>
/// Like <see cref="TranscodeWorkspace"/>, every path is derived from the id, canonicalised and confined
/// under the root, and a directory or file that is a link is refused rather than followed: this code
/// deletes recursively.
/// </para>
/// </summary>
public sealed partial class PreparedCopyStore(PlaybackOptions options, ILogger<PreparedCopyStore> logger)
{
    public const string FileName = "copy.mp4";
    internal const string RunDirectory = "run";
    internal const string IndexName = "pieces.txt";
    internal const string ListName = "pieces.ffconcat";
    internal const string PartName = "copy.mp4.part";
    internal const string VideoDoneName = "video.done";

    /// <summary>The most of a playlist or index that is read. A film of six-second pieces needs well under a megabyte.</summary>
    private const long MaxTextBytes = 4 * 1024 * 1024;

    [GeneratedRegex(@"^seg_[0-9]{1,9}\.ts$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex PieceName();

    /// <summary>Every name this store writes into a copy's directory, a temporary of the index included.</summary>
    [GeneratedRegex(
        @"^(seg_[0-9]{1,9}\.ts|pieces\.txt(\.tmp)?|pieces\.ffconcat|copy\.mp4(\.part)?|video\.done)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 250)]
    private static partial Regex CopyFileName();

    /// <summary>What FFmpeg writes into a pass's directory: its playlist and its pieces.</summary>
    [GeneratedRegex(@"^(manifest\.m3u8|seg_[0-9]{1,9}\.ts)(\.tmp)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex PassFileName();

    /// <summary>
    /// Creates the copy's directory if needed and empties its <c>run/</c> directory for a new pass.
    /// Null when the directory cannot be confined under the root or is a link.
    /// </summary>
    public string? PreparePass(Guid copyId)
    {
        if (Confine(copyId) is not { } directory)
        {
            return null;
        }

        Directory.CreateDirectory(directory);
        if (IsLink(directory))
        {
            return null;
        }

        var run = Path.Combine(directory, RunDirectory);
        RemoveDirectory(run);
        Directory.CreateDirectory(run);
        return run;
    }

    /// <summary>
    /// Moves the pieces the last pass finished — the ones its playlist lists — up beside the index,
    /// appends them to it, and drops anything else: the piece a pass was cut off in, or a stray file.
    /// Safe to repeat, and safe after a crash at any point: a piece is in the index only once it is moved.
    /// </summary>
    /// <returns>Every piece kept, in order.</returns>
    public IReadOnlyList<PreparedPiece> Commit(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || !Directory.Exists(directory) || IsLink(directory))
        {
            return [];
        }

        var pieces = ReadIndex(directory).ToList();
        var known = pieces.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var run = Path.Combine(directory, RunDirectory);
        var manifest = Path.Combine(run, Encoding.FfmpegCommand.ManifestName);
        if (Directory.Exists(run) && !IsLink(run) && ReadText(manifest) is { } playlist)
        {
            var added = false;
            foreach (var piece in Listed(playlist))
            {
                if (known.Contains(piece.Name))
                {
                    continue;
                }

                // A piece is kept if it is still in the pass's directory, or already beside the index because
                // a commit cut short moved it there. Anything else is a hole, and nothing after a hole can be
                // kept: the next pass starts at the end of the index, so a later piece would skip film.
                var from = Path.Combine(run, piece.Name);
                var to = Path.Combine(directory, piece.Name);
                if (File.Exists(from) && !IsLink(from))
                {
                    File.Move(from, to, overwrite: true);
                }
                else if (!File.Exists(to) || IsLink(to))
                {
                    break;
                }

                pieces.Add(piece);
                known.Add(piece.Name);
                added = true;
            }

            if (added)
            {
                WriteIndex(directory, pieces);
            }
        }

        RemoveDirectory(run);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (PieceName().IsMatch(name) && !known.Contains(name))
            {
                File.Delete(file);
            }
        }

        return pieces;
    }

    /// <summary>The copy's own directory, which every FFmpeg working on it names on its command line; null when it cannot be confined.</summary>
    public string? DirectoryPath(Guid copyId) => Confine(copyId);

    /// <summary>The directory a pass writes into, as FFmpeg's own command line names it; null when it cannot be confined.</summary>
    public string? PassPath(Guid copyId) =>
        Confine(copyId) is { } directory ? Path.Combine(directory, RunDirectory) : null;

    /// <summary>Records that a pass reached the end of the picture, so a restart goes straight to joining.</summary>
    public void MarkVideoDone(Guid copyId)
    {
        if (Confine(copyId) is { } directory && Directory.Exists(directory) && !IsLink(directory))
        {
            File.WriteAllText(Path.Combine(directory, VideoDoneName), string.Empty);
        }
    }

    /// <summary>Whether a pass already reached the end of the picture.</summary>
    public bool IsVideoDone(Guid copyId) =>
        Confine(copyId) is { } directory && File.Exists(Path.Combine(directory, VideoDoneName));

    /// <summary>How many seconds of video the pass in progress has finished so far; 0 when it has none yet.</summary>
    public double PassSeconds(Guid copyId) =>
        Confine(copyId) is { } directory
        && ReadText(Path.Combine(directory, RunDirectory, Encoding.FfmpegCommand.ManifestName)) is { } playlist
            ? HlsPlaylist.EncodedSeconds(playlist)
            : 0;

    /// <summary>Writes the list FFmpeg joins the pieces from: bare names, so nothing beside the list is ever opened.</summary>
    public string? WriteJoinList(Guid copyId, IReadOnlyList<PreparedPiece> pieces)
    {
        if (Confine(copyId) is not { } directory || IsLink(directory))
        {
            return null;
        }

        var text = new StringBuilder("ffconcat version 1.0\n");
        foreach (var piece in pieces.Where(p => PieceName().IsMatch(p.Name)))
        {
            text.Append("file ").Append(piece.Name).Append('\n');
        }

        var path = Path.Combine(directory, ListName);
        File.WriteAllText(path, text.ToString());
        return path;
    }

    /// <summary>Where the joined file is written before it is whole.</summary>
    public string? PartPath(Guid copyId) => Confine(copyId) is { } directory ? Path.Combine(directory, PartName) : null;

    /// <summary>
    /// Moves the joined file into place and removes the pieces, the index and the list. The rename comes
    /// first: a crash after it leaves a finished copy with leftovers, never a half-written one in place.
    /// </summary>
    /// <returns>The copy's size, or null when the joined file is missing.</returns>
    public long? Finish(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || IsLink(directory))
        {
            return null;
        }

        var part = Path.Combine(directory, PartName);
        var target = Path.Combine(directory, FileName);
        if (File.Exists(part) && !IsLink(part))
        {
            File.Move(part, target, overwrite: true);
        }

        if (!File.Exists(target) || IsLink(target))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (name != FileName)
            {
                File.Delete(file);
            }
        }

        RemoveDirectory(Path.Combine(directory, RunDirectory));
        return new FileInfo(target).Length;
    }

    /// <summary>The finished copy's file, or null when there is none to serve.</summary>
    public string? FilePath(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || IsLink(directory))
        {
            return null;
        }

        var path = Path.Combine(directory, FileName);
        return File.Exists(path) && !IsLink(path) ? path : null;
    }

    /// <summary>Everything the copy's directory holds right now, in bytes; 0 when it has nothing.</summary>
    public long BytesOf(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || !Directory.Exists(directory) || IsLink(directory))
        {
            return 0;
        }

        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(file => file.Length);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>The space left on the volume that holds the root, or null when the platform will not say.</summary>
    public long? FreeBytes()
    {
        try
        {
            var root = Path.GetFullPath(options.PreparedRoot);
            Directory.CreateDirectory(root);
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Removes a copy's directory. Idempotent and never throws; false when there was nothing it could remove.</summary>
    public bool Remove(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || !Directory.Exists(directory))
        {
            return false;
        }

        if (IsLink(directory))
        {
            logger.LogWarning("Refusing to remove prepared copy {CopyId}: its directory is a link.", copyId);
            return false;
        }

        return RemoveDirectory(directory);
    }

    /// <summary>
    /// Whether a copy's directory holds nothing but what this store and FFmpeg write there, with no link
    /// anywhere. A directory no copy names is removed only when this is true: an id is only a GUID, and a
    /// GUID-named directory under a misconfigured root may well be somebody else's. False whenever it cannot tell.
    /// </summary>
    public bool HoldsOnlyCopyFiles(Guid copyId)
    {
        if (Confine(copyId) is not { } directory || !Directory.Exists(directory) || IsLink(directory))
        {
            return false;
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var name = Path.GetFileName(entry);
                if (IsLink(entry))
                {
                    return false;
                }

                if (Directory.Exists(entry))
                {
                    if (name != RunDirectory
                        || Directory.EnumerateFileSystemEntries(entry)
                            .Any(file => IsLink(file) || Directory.Exists(file) || !PassFileName().IsMatch(Path.GetFileName(file))))
                    {
                        return false;
                    }
                }
                else if (!CopyFileName().IsMatch(name))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The copies that have a directory under the root: direct children named by an id, and nothing else.</summary>
    public IReadOnlyList<Guid> Directories()
    {
        try
        {
            var root = Path.GetFullPath(options.PreparedRoot);
            if (!Directory.Exists(root))
            {
                return [];
            }

            return [.. Directory.EnumerateDirectories(root)
                .Select(path => Guid.TryParseExact(Path.GetFileName(path), "D", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)];
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(failure, "Could not list the prepared copy root {Root}.", options.PreparedRoot);
            return [];
        }
    }

    /// <summary>Pure: the pieces a playlist lists, in order, with their durations. Anything else is skipped.</summary>
    internal static IEnumerable<PreparedPiece> Listed(string playlist)
    {
        const string Tag = "#EXTINF:";
        double? seconds = null;
        using var reader = new StringReader(playlist);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith(Tag, StringComparison.Ordinal))
            {
                var value = line.AsSpan(Tag.Length);
                var comma = value.IndexOf(',');
                seconds = double.TryParse(comma >= 0 ? value[..comma] : value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    && double.IsFinite(parsed) && parsed > 0
                        ? parsed
                        : null;
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                if (seconds is { } duration && PieceName().IsMatch(line))
                {
                    yield return new PreparedPiece(line, duration);
                }

                seconds = null;
            }
        }
    }

    private IReadOnlyList<PreparedPiece> ReadIndex(string directory)
    {
        if (ReadText(Path.Combine(directory, IndexName)) is not { } text)
        {
            return [];
        }

        var pieces = new List<PreparedPiece>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var space = line.IndexOf(' ');
            if (space <= 0
                || !PieceName().IsMatch(line[..space])
                || !double.TryParse(line.AsSpan(space + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || !double.IsFinite(seconds) || seconds <= 0)
            {
                continue;
            }

            // A piece the index names but the disk lost ends the index there: what follows would leave a hole.
            if (!File.Exists(Path.Combine(directory, line[..space])))
            {
                break;
            }

            pieces.Add(new PreparedPiece(line[..space], seconds));
        }

        return pieces;
    }

    private static void WriteIndex(string directory, IReadOnlyList<PreparedPiece> pieces)
    {
        var text = new StringBuilder();
        foreach (var piece in pieces)
        {
            text.Append(piece.Name).Append(' ').Append(piece.Seconds.ToString("0.######", CultureInfo.InvariantCulture)).Append('\n');
        }

        // Written beside and renamed over: a crash leaves the old index or the new one, never half of one.
        var path = Path.Combine(directory, IndexName);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text.ToString());
        File.Move(temporary, path, overwrite: true);
    }

    private static string? ReadText(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.LinkTarget is null && file.Length <= MaxTextBytes ? File.ReadAllText(path) : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null; // mid-rename: the next read sees it
        }
    }

    private bool RemoveDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        try
        {
            if (IsLink(directory))
            {
                return false;
            }

            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(failure, "Could not remove a prepared copy directory; the next pass tries again.");
            return false;
        }
    }

    /// <summary>
    /// Whether something is there and is a link. Nothing there is not a link: there is nothing to follow.
    /// A path that cannot be read counts as one: every caller refuses a link, so refusing is the safe answer.
    /// </summary>
    private static bool IsLink(string path)
    {
        try
        {
            return (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null)
                && File.ResolveLinkTarget(path, returnFinalTarget: false) is not null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private string? Confine(Guid copyId)
    {
        string root;
        string candidate;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.PreparedRoot));
            candidate = Path.GetFullPath(Path.Combine(root, copyId.ToString("D")));
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException or PathTooLongException)
        {
            logger.LogWarning(failure, "The prepared copy root {Root} is not a usable path.", options.PreparedRoot);
            return null;
        }

        return candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? candidate : null;
    }
}
