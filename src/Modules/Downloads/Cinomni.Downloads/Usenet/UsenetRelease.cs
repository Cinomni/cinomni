using System.Globalization;
using System.Text.RegularExpressions;

namespace Cinomni.Downloads.Usenet;

/// <summary>What a file an NZB names is to this installation.</summary>
public enum NzbFileRole
{
    /// <summary>A video, imported as it is.</summary>
    Video,

    /// <summary>A volume of a rar, 7z, zip or tar archive, unpacked once the release is whole.</summary>
    Archive,

    /// <summary>A piece of a video cut into numbered files (<c>Film.mkv.001</c>), joined back in order.</summary>
    SplitVideo,

    /// <summary>The par2 file that describes the release, small, fetched to verify it.</summary>
    ParityIndex,

    /// <summary>A par2 recovery volume, fetched only when verification says blocks are missing.</summary>
    ParityRecovery,

    /// <summary>Anything else (nfo, sfv, a picture): never fetched.</summary>
    Other,
}

/// <summary>Which of the programs that repair and unpack a release this server has.</summary>
public sealed record UsenetToolAvailability(bool Par2, bool Unar, bool Lsar)
{
    public bool CanUnpack => Unar && Lsar;

    public static UsenetToolAvailability All { get; } = new(true, true, true);

    public static UsenetToolAvailability None { get; } = new(false, false, false);
}

/// <summary>Plain-language reasons a release is refused before anything is fetched.</summary>
public static partial class NzbPolicy
{
    public const string NoVideo = "The NZB has no video file this installation can import.";

    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts", ".webm", ".mpg", ".mpeg",
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rar", ".7z", ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz",
    };

    /// <summary>The video extensions Import accepts. Downloads keeps its own copy: modules do not share implementations.</summary>
    public static bool IsVideo(string name) => Video.Contains(Path.GetExtension(name));

    /// <summary>Why a packed release cannot be unpacked on this server, naming the program it lacks.</summary>
    public static string MissingUnpacker(UsenetOptions options, UsenetToolAvailability tools)
    {
        var missing = new List<string>();
        if (!tools.Unar)
        {
            missing.Add($"'{options.UnarPath}'");
        }

        if (!tools.Lsar)
        {
            missing.Add($"'{options.LsarPath}'");
        }

        return $"This release is packed, and unpacking it needs {string.Join(" and ", missing)}, which this server does not have. It was not downloaded.";
    }

    public static NzbFileRole Role(string name)
    {
        var extension = Path.GetExtension(name);
        if (extension.Equals(".par2", StringComparison.OrdinalIgnoreCase))
        {
            return RecoveryVolume().IsMatch(name) ? NzbFileRole.ParityRecovery : NzbFileRole.ParityIndex;
        }

        if (Video.Contains(extension))
        {
            return NzbFileRole.Video;
        }

        if (ArchiveExtensions.Contains(extension) || ContinuationVolume().IsMatch(extension))
        {
            return NzbFileRole.Archive;
        }

        if (NumberedPiece().IsMatch(extension))
        {
            // Film.mkv.001 is a video cut into pieces; release.7z.001 or release.001 is an archive's volume.
            return Video.Contains(Path.GetExtension(Path.GetFileNameWithoutExtension(name)))
                ? NzbFileRole.SplitVideo
                : NzbFileRole.Archive;
        }

        return NzbFileRole.Other;
    }

    /// <summary>The number of recovery blocks a volume's name says it holds (<c>.vol07+08.par2</c> holds 8), or null.</summary>
    public static int? RecoveryBlocks(string name)
    {
        var match = RecoveryVolume().Match(name);
        return match.Success && int.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : null;
    }

    /// <summary>
    /// The volume an archive is opened from: <c>.part1.rar</c> (however padded), a <c>.rar</c> that is not a
    /// later part, <c>.7z</c>, <c>.zip</c>, a tar, or the <c>.001</c> of a numbered set. The program finds the
    /// rest of the volumes beside it.
    /// </summary>
    public static bool IsFirstVolume(string name)
    {
        var part = RarPart().Match(name);
        if (part.Success)
        {
            return int.TryParse(part.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number == 1;
        }

        var extension = Path.GetExtension(name);
        if (ArchiveExtensions.Contains(extension))
        {
            return true;
        }

        return NumberedPiece().IsMatch(extension) && int.Parse(extension[1..], NumberStyles.None, CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>
    /// The volumes to open, one per archive: <see cref="IsFirstVolume"/> for named sets, and for a
    /// numbered set (<c>.000</c>/<c>.001</c>, <c>.002</c>…) whichever piece has the lowest number, since
    /// posters count from either.
    /// </summary>
    public static IReadOnlyList<string> FirstVolumes(IEnumerable<string> archives)
    {
        var first = new List<string>();
        var lowest = new Dictionary<string, (int Number, string Name)>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in archives)
        {
            var extension = Path.GetExtension(name);
            if (NumberedPiece().IsMatch(extension))
            {
                var stem = name[..^extension.Length];
                var number = int.Parse(extension[1..], NumberStyles.None, CultureInfo.InvariantCulture);
                if (!lowest.TryGetValue(stem, out var known) || number < known.Number)
                {
                    lowest[stem] = (number, name);
                }
            }
            else if (IsFirstVolume(name))
            {
                first.Add(name);
            }
        }

        first.AddRange(lowest.Values.Select(entry => entry.Name));
        return first;
    }

    [GeneratedRegex(@"\.vol[0-9]{1,6}\+(?<count>[0-9]{1,6})\.par2$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RecoveryVolume();

    [GeneratedRegex(@"^\.[rsz][0-9]{2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ContinuationVolume();

    [GeneratedRegex(@"^\.[0-9]{3}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NumberedPiece();

    [GeneratedRegex(@"\.part(?<number>[0-9]{1,4})\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RarPart();
}

/// <summary>
/// An NZB read for what it means to this installation: which files are video, which are archive volumes
/// to unpack, which par2 file verifies it and which recovery volumes could repair it. Which files are
/// fetched follows from this and from the programs the server has.
/// </summary>
internal sealed class UsenetRelease
{
    private UsenetRelease(IReadOnlyList<(NzbFile File, NzbFileRole Role)> files, NzbFile? index, IReadOnlyList<NzbFile> recovery)
    {
        Files = files;
        Index = index;
        Recovery = recovery;
    }

    public IReadOnlyList<(NzbFile File, NzbFileRole Role)> Files { get; }

    /// <summary>The par2 file the release is verified with, or null when it carries none.</summary>
    public NzbFile? Index { get; }

    /// <summary>The recovery volumes of <see cref="Index"/>'s set, smallest first.</summary>
    public IReadOnlyList<NzbFile> Recovery { get; }

    public bool HasArchives => Files.Any(f => f.Role == NzbFileRole.Archive);

    public bool HasSplitVideo => Files.Any(f => f.Role == NzbFileRole.SplitVideo);

    public bool HasContent => Files.Any(f => f.Role is NzbFileRole.Video or NzbFileRole.Archive or NzbFileRole.SplitVideo);

    /// <summary>The recovery blocks the release carries, by its volumes' names; null names are counted as unknown.</summary>
    public int KnownRecoveryBlocks => Recovery.Sum(volume => NzbPolicy.RecoveryBlocks(volume.Name) ?? 0);

    public bool HasUnknownRecovery => Recovery.Any(volume => NzbPolicy.RecoveryBlocks(volume.Name) is null);

    internal static UsenetRelease From(NzbDocument document)
    {
        var files = document.Files
            .GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Select(file => (File: file, Role: NzbPolicy.Role(file.Name)))
            .ToList();

        var indexes = files.Where(f => f.Role == NzbFileRole.ParityIndex).Select(f => f.File).ToList();
        var volumes = files.Where(f => f.Role == NzbFileRole.ParityRecovery).Select(f => f.File).ToList();

        // One recovery set: the index whose name the most volumes share. A release with several sets is
        // rare, and a second set's index is then simply not used.
        var index = indexes
            .OrderByDescending(candidate => volumes.Count(volume => SameSet(candidate, volume)))
            .ThenBy(candidate => Bytes(candidate))
            .FirstOrDefault();
        var recovery = index is null
            ? volumes
            : volumes.Where(volume => SameSet(index, volume)).ToList();

        // A release whose index file was never posted can still be verified from a recovery volume: each
        // carries the same description of the set. The smallest one stands in for it.
        if (index is null && recovery.Count > 0)
        {
            index = recovery.OrderBy(Bytes).First();
            recovery = recovery.Where(volume => !ReferenceEquals(volume, index)).ToList();
        }

        return new UsenetRelease(files, index, recovery.OrderBy(volume => NzbPolicy.RecoveryBlocks(volume.Name) ?? int.MaxValue).ToList());
    }

    /// <summary>Why this release is not downloaded on this server, or null when it can be.</summary>
    public string? Refusal(UsenetOptions options, UsenetToolAvailability tools)
    {
        if (!HasContent)
        {
            return NzbPolicy.NoVideo;
        }

        return HasArchives && !tools.CanUnpack ? NzbPolicy.MissingUnpacker(options, tools) : null;
    }

    /// <summary>Whether a missing article can be rebuilt: the release carries par2 and the server has par2.</summary>
    public bool CanRepair(UsenetToolAvailability tools) => tools.Par2 && Index is not null;

    /// <summary>Whether the finished download needs verifying, repairing or unpacking before Import may have it.</summary>
    public bool NeedsFinishing(UsenetToolAvailability tools) => CanRepair(tools) || HasArchives || HasSplitVideo;

    /// <summary>
    /// The files fetched: the content, the par2 index when it can be used, and the recovery volumes a
    /// verification has asked for. The other recovery volumes are usually most of the par2 data and are
    /// fetched only when blocks turn out to be missing.
    /// </summary>
    public IReadOnlyList<NzbFile> FetchSet(UsenetToolAvailability tools, IReadOnlySet<string> chosenRecovery)
    {
        var wanted = Files
            .Where(f => f.Role is NzbFileRole.Video or NzbFileRole.Archive or NzbFileRole.SplitVideo)
            .Select(f => f.File)
            .ToList();
        if (CanRepair(tools))
        {
            wanted.Add(Index!);
            wanted.AddRange(Recovery.Where(volume => chosenRecovery.Contains(volume.Name)));
        }

        return wanted;
    }

    /// <summary>
    /// The recovery volumes to fetch next for <paramref name="needed"/> more blocks: the set, among those
    /// not fetched yet, whose blocks cover the need with the least left over. Volumes whose name does not
    /// say how many blocks they hold are added only when the ones that do cannot cover the need. Empty
    /// when there is nothing left to fetch.
    /// </summary>
    public IReadOnlyList<NzbFile> ChooseRecovery(int needed, IReadOnlySet<string> alreadyChosen)
    {
        var left = Recovery.Where(volume => !alreadyChosen.Contains(volume.Name)).ToList();
        var known = left.Where(volume => NzbPolicy.RecoveryBlocks(volume.Name) is not null).ToList();
        var total = known.Sum(volume => (long)NzbPolicy.RecoveryBlocks(volume.Name)!.Value);
        if (total < needed)
        {
            return left;
        }

        if (needed <= 0)
        {
            return [];
        }

        return total <= MaxExactBlocks && known.Count * total <= MaxExactWork
            ? FewestBlocks(known, needed, (int)total)
            : Greedy(known, needed);
    }

    /// <summary>Beyond this many blocks on offer the exact choice is not worth its memory; the greedy one is close.</summary>
    private const int MaxExactBlocks = 1_000_000;

    /// <summary>
    /// Volumes times blocks the exact choice may step through: tens of millions of array steps, well
    /// under a second. A hostile NZB listing tens of thousands of volumes gets the greedy choice instead.
    /// </summary>
    private const long MaxExactWork = 20_000_000;

    /// <summary>
    /// The smallest total that reaches <paramref name="needed"/>, found exactly: which totals each volume
    /// can be added to reach, each volume used once. Posters size volumes in powers of two, where the
    /// answer is the need's own binary form; this finds it for any sizes.
    /// </summary>
    private static List<NzbFile> FewestBlocks(List<NzbFile> volumes, int needed, int total)
    {
        // by[sum] = the volume that first reached this total, and from[sum] the total it was added to.
        var by = new int[total + 1];
        var from = new int[total + 1];
        Array.Fill(by, -1);
        var reachable = new bool[total + 1];
        reachable[0] = true;
        for (var index = 0; index < volumes.Count; index++)
        {
            var blocks = NzbPolicy.RecoveryBlocks(volumes[index].Name)!.Value;
            for (var sum = total; sum >= blocks; sum--)
            {
                if (!reachable[sum] && reachable[sum - blocks])
                {
                    reachable[sum] = true;
                    by[sum] = index;
                    from[sum] = sum - blocks;
                }
            }
        }

        var best = needed;
        while (!reachable[best])
        {
            best++;
        }

        var chosen = new List<NzbFile>();
        for (var sum = best; sum > 0; sum = from[sum])
        {
            chosen.Add(volumes[by[sum]]);
        }

        chosen.Reverse();
        return chosen;
    }

    private static List<NzbFile> Greedy(List<NzbFile> volumes, int needed)
    {
        var chosen = new List<NzbFile>();
        long sum = 0;
        foreach (var volume in volumes.OrderByDescending(volume => NzbPolicy.RecoveryBlocks(volume.Name)!.Value))
        {
            if (sum >= needed)
            {
                break;
            }

            chosen.Add(volume);
            sum += NzbPolicy.RecoveryBlocks(volume.Name)!.Value;
        }

        return chosen;
    }

    private static bool SameSet(NzbFile index, NzbFile volume)
    {
        var stem = Path.GetFileNameWithoutExtension(index.Name);
        return volume.Name.StartsWith(stem + ".vol", StringComparison.OrdinalIgnoreCase);
    }

    private static long Bytes(NzbFile file) => file.Segments.Sum(segment => segment.Bytes);
}
