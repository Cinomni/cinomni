using System.Globalization;
using System.Text.Json;

namespace Cinomni.Downloads.Usenet;

/// <summary>Whether an archive may be unpacked, and if not, why, in words an operator can act on.</summary>
public sealed record ArchiveVerdict(string? Refusal, long UnpackedBytes, int Entries, int VideoEntries)
{
    public bool Accepted => Refusal is null;

    public static ArchiveVerdict Refuse(string reason) => new(reason, 0, 0, 0);
}

/// <summary>
/// The most an archive may unpack to: twice what it occupies packed (a video does not compress, so a
/// release that would grow more than that is not a video release), plus a little room for the small
/// files a release carries beside it, and never more than the disk can take with some to spare.
/// </summary>
public sealed record UnpackBound(long Bytes, bool LimitedByDisk)
{
    public const long Slack = 64L * 1024 * 1024;
    public const long DiskReserve = 1024L * 1024 * 1024;
    public const int Expansion = 2;

    public static UnpackBound For(long packedBytes, long? freeBytes)
    {
        var byShape = SaturatingAdd(SaturatingMultiply(Math.Max(0, packedBytes), Expansion), Slack);
        if (freeBytes is { } free && free - DiskReserve < byShape)
        {
            return new UnpackBound(Math.Max(0, free - DiskReserve), LimitedByDisk: true);
        }

        return new UnpackBound(byShape, LimitedByDisk: false);
    }

    private static long SaturatingMultiply(long value, int factor) =>
        value > long.MaxValue / factor ? long.MaxValue : value * factor;

    private static long SaturatingAdd(long value, long more) =>
        value > long.MaxValue - more ? long.MaxValue : value + more;
}

/// <summary>
/// Decides from <c>lsar -j</c>'s listing whether an archive is unpacked, before a byte of it is. The
/// listing describes hostile input, so it is read strictly: every entry must name a relative path inside
/// the archive, be a plain file or folder (no link, no device, no pipe), be unencrypted and state its
/// size; the whole must stay under the bound and hold at least one video. Anything the listing does not
/// make certain is a refusal, never a guess.
/// </summary>
public static class ArchiveListing
{
    public const int MaxEntries = 10_000;
    public const int MaxNameLength = 1024;
    public const int MaxDepth = 32;

    /// <summary>The most of lsar's output that is read; a listing longer than this is refused unread.</summary>
    public const int OutputLimit = 8 * 1024 * 1024;

    public const string Unreadable =
        "The archive could not be read (it may be damaged, or protected by a password), so it was not unpacked.";

    public const string Encrypted =
        "The archive is protected by a password, which this installation does not have, so it was not unpacked.";

    public const string HoldsLink = "The archive holds a link, which is never unpacked.";

    public const string HoldsDevice = "The archive holds a device or a pipe, which is never unpacked.";

    public const string Escapes = "The archive names a file outside its own folder, so it was not unpacked.";

    public const string NoSize = "The archive does not state how large its files are, so it was not unpacked.";

    public const string NoVideo = "The archive holds no video file this installation can import.";

    public static readonly string TooManyEntries =
        string.Create(CultureInfo.InvariantCulture, $"The archive holds more than {MaxEntries} entries, so it was not unpacked.");

    /// <summary>Flags an entry may carry. Any other <c>XADIs…</c> flag that is set refuses the archive.</summary>
    private static readonly HashSet<string> HarmlessFlags = new(StringComparer.Ordinal) { "XADIsDirectory", "XADIsSolid" };

    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;
    private const int Directory = 0x4000;

    public static ArchiveVerdict Judge(string json, UnpackBound bound)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return ArchiveVerdict.Refuse(Unreadable);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("lsarContents", out var contents)
                || contents.ValueKind != JsonValueKind.Array)
            {
                return ArchiveVerdict.Refuse(Unreadable);
            }

            if (root.TryGetProperty("lsarProperties", out var properties)
                && properties.ValueKind == JsonValueKind.Object
                && IsSet(properties, "XADIsEncrypted"))
            {
                return ArchiveVerdict.Refuse(Encrypted);
            }

            if (contents.GetArrayLength() > MaxEntries)
            {
                return ArchiveVerdict.Refuse(TooManyEntries);
            }

            long total = 0;
            var entries = 0;
            var videos = 0;
            foreach (var entry in contents.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    return ArchiveVerdict.Refuse(Unreadable);
                }

                if (Refusal(entry) is { } refusal)
                {
                    return ArchiveVerdict.Refuse(refusal);
                }

                entries++;
                if (IsSet(entry, "XADIsDirectory"))
                {
                    continue;
                }

                if (!entry.TryGetProperty("XADFileSize", out var size) || !size.TryGetInt64(out var bytes) || bytes < 0)
                {
                    return ArchiveVerdict.Refuse(NoSize);
                }

                total = bytes > long.MaxValue - total ? long.MaxValue : total + bytes;
                if (total > bound.Bytes)
                {
                    return ArchiveVerdict.Refuse(TooLarge(total, bound));
                }

                if (NzbPolicy.IsVideo(entry.GetProperty("XADFileName").GetString()!))
                {
                    videos++;
                }
            }

            return videos == 0 ? ArchiveVerdict.Refuse(NoVideo) : new ArchiveVerdict(null, total, entries, videos);
        }
    }

    public static string TooLarge(long total, UnpackBound bound) => bound.LimitedByDisk
        ? $"The archive would unpack to {Size(total)}, and the disk has room for {Size(bound.Bytes)} beside what it keeps free, so it was not unpacked."
        : $"The archive would unpack to {Size(total)}, more than the {Size(bound.Bytes)} allowed for it (twice its packed size), so it was not unpacked.";

    /// <summary>A size the way an operator reads one.</summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} GB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes"),
    };

    private static string? Refusal(JsonElement entry)
    {
        if (!entry.TryGetProperty("XADFileName", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            return Unreadable;
        }

        if (!IsContainedPath(nameElement.GetString()!))
        {
            return Escapes;
        }

        foreach (var property in entry.EnumerateObject())
        {
            if (property.Name.StartsWith("XADIs", StringComparison.Ordinal)
                && !HarmlessFlags.Contains(property.Name)
                && IsTruthy(property.Value))
            {
                return property.Name switch
                {
                    "XADIsEncrypted" => Encrypted,
                    "XADIsLink" or "XADIsHardLink" or "XADIsSymbolicLink" => HoldsLink,
                    "XADIsCharacterDevice" or "XADIsBlockDevice" or "XADIsFIFO" or "XADIsSocket" => HoldsDevice,
                    _ => Unreadable,
                };
            }
        }

        if (entry.TryGetProperty("XADLinkDestination", out _))
        {
            return HoldsLink;
        }

        if (entry.TryGetProperty("XADPosixPermissions", out var mode) && mode.TryGetInt64(out var bits))
        {
            var type = (int)(bits & FileTypeMask);
            if (type == 0xA000)
            {
                return HoldsLink;
            }

            if (type is not (0 or RegularFile or Directory))
            {
                return HoldsDevice;
            }
        }

        return null;
    }

    /// <summary>
    /// A path that stays inside the folder it is unpacked into: relative, no <c>..</c>, no drive, no
    /// control character, not absurdly long or deep. The program would sanitise such a name itself;
    /// an archive that needs it is not one this installation unpacks.
    /// </summary>
    public static bool IsContainedPath(string name)
    {
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl) || name.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        if (name[0] is '/' or '\\' || (name.Length >= 2 && name[1] == ':'))
        {
            return false;
        }

        var segments = name.Split('/', '\\');
        return segments.Length <= MaxDepth && !segments.Any(segment => segment == "..");
    }

    private static bool IsSet(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && IsTruthy(value);

    private static bool IsTruthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => !value.TryGetInt64(out var number) || number != 0,
        JsonValueKind.String => value.GetString() is { Length: > 0 } text && text != "0",
        _ => false,
    };
}
