using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cinomni.Downloads.Usenet;

/// <summary>What par2 said about a release.</summary>
public enum ParityVerdict
{
    /// <summary>Every file is whole; nothing to repair.</summary>
    Intact,

    /// <summary>Damaged, and the recovery data on disk is enough to repair it.</summary>
    Repairable,

    /// <summary>Damaged, and par2 needs more recovery blocks than are on disk (<see cref="ParityReport.NeededBlocks"/>).</summary>
    NeedsMoreBlocks,

    /// <summary>A repair ran and every file now verifies.</summary>
    Repaired,

    /// <summary>par2 could not read the recovery set, or failed for a reason more blocks would not fix.</summary>
    Unusable,
}

/// <summary>par2's verdict, the number of blocks it still needs, and the files it named.</summary>
/// <param name="Targets">The files par2 named as part of the set it checked, as it printed them.</param>
public sealed record ParityReport(ParityVerdict Verdict, int? NeededBlocks, int DamagedFiles, int MissingFiles, IReadOnlySet<string> Targets)
{
    public static ParityReport Unusable { get; } = new(ParityVerdict.Unusable, null, 0, 0, new HashSet<string>());
}

/// <summary>
/// Reads what <c>par2 verify -q</c> and <c>par2 repair -q</c> print. The verdict comes from the exit
/// code, which par2cmdline documents (0 nothing to do or repaired, 1 repair possible, 2 repair not
/// possible); the output adds how many blocks are short. A line that names a target is only believed
/// when it has the exact shape par2 prints, and the name in it is a plain file name.
/// </summary>
public static partial class Par2Report
{
    /// <summary>The most of par2's stdout a run keeps. The verdict is in its last few lines.</summary>
    public const int OutputLimit = 256 * 1024;

    public static ParityReport FromVerify(ToolRun run) => From(run, repair: false);

    public static ParityReport FromRepair(ToolRun run) => From(run, repair: true);

    private static ParityReport From(ToolRun run, bool repair)
    {
        if (!run.Launched || run.TimedOut || run.Stopped || run.ExitCode is null)
        {
            return ParityReport.Unusable;
        }

        var lines = run.Output.Replace("\r", "\n", StringComparison.Ordinal).Split('\n');
        var targets = lines
            .Select(line => TargetLine().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);
        var damaged = lines.Count(line => TargetLine().Match(line) is { Success: true } match && match.Groups["state"].Value.StartsWith("damaged", StringComparison.Ordinal));
        var missing = lines.Count(line => TargetLine().Match(line) is { Success: true } match && match.Groups["state"].Value.StartsWith("missing", StringComparison.Ordinal));
        var needed = lines
            .Select(line => NeedLine().Match(line))
            .Where(match => match.Success)
            .Select(match => int.TryParse(match.Groups["blocks"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var blocks) ? blocks : (int?)null)
            .LastOrDefault();

        var verdict = run.ExitCode switch
        {
            0 => repair ? ParityVerdict.Repaired : ParityVerdict.Intact,
            1 when !repair => ParityVerdict.Repairable,
            2 when needed is > 0 => ParityVerdict.NeedsMoreBlocks,
            _ => ParityVerdict.Unusable,
        };
        return new ParityReport(verdict, verdict == ParityVerdict.NeedsMoreBlocks ? needed : null, damaged, missing, targets);
    }

    /// <summary>
    /// True when every line par2 printed about a target names a plain file in the release's folder. A
    /// line that starts like a target line but does not have its shape is a name par2 could not print on
    /// one line, which is reason enough not to let it write anything.
    /// </summary>
    public static bool NamesOnlyPlainFiles(string output)
    {
        foreach (var line in output.Replace("\r", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (!line.StartsWith("Target:", StringComparison.Ordinal))
            {
                continue;
            }

            var match = TargetLine().Match(line);
            if (!match.Success || !ParityNames.IsPlainName(match.Groups["name"].Value))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex("""^Target: "(?<name>[^"\r\n]*)" - (?<state>found|missing|damaged\. Found [0-9]+ of [0-9]+ data blocks)\.$""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TargetLine();

    [GeneratedRegex("^You need (?<blocks>[0-9]{1,9}) more recovery blocks? to be able to repair\\.$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NeedLine();
}

/// <summary>
/// Reads the file names a par2 recovery set describes, straight from its packets, before par2 is let
/// loose on the folder. A repair writes every file the set names, and the set is the poster's: a name
/// with a directory in it would put a file wherever the poster chose. Only a set whose every name is a
/// plain file name is repaired.
/// <para>
/// The layout is the one the PAR 2.0 specification publishes: each packet starts with the magic
/// <c>PAR2\0PKT</c>, an 8-byte little-endian length, a 16-byte checksum, a 16-byte set id and a 16-byte
/// type; a file description packet (type <c>PAR 2.0\0FileDesc</c>) carries a 16-byte file id, two
/// 16-byte checksums and an 8-byte length before the name. Every occurrence of the magic is read, not
/// only the packets par2 would accept, so the check covers at least what par2 could ever use.
/// </para>
/// </summary>
public static class ParityNames
{
    private const int HeaderBytes = 64;
    private const int DescriptionFields = 56;

    /// <summary>A name is at most this many bytes; anything longer is not a release's file name.</summary>
    private const int MaxNameBytes = 1024;

    private static readonly byte[] Magic = "PAR2\0PKT"u8.ToArray();
    private static readonly byte[] FileDescription = "PAR 2.0\0FileDesc"u8.ToArray();

    /// <summary>
    /// A single path segment par2 may write in a release's folder: no separator, no drive, no control
    /// character, nothing starting with a dot (which covers <c>.</c>, <c>..</c> and every working file
    /// of this module), and not the release's own NZB.
    /// </summary>
    public static bool IsPlainName(string name) =>
        name.Length is > 0 and <= 255
        && name[0] != '.'
        && !name.Equals(UsenetWorkspace.NzbFile, StringComparison.OrdinalIgnoreCase)
        && name.IndexOfAny(['/', '\\', ':', '\0']) < 0
        && !name.Any(char.IsControl);

    /// <summary>The first name in these par2 files that is not a plain file name, or null when there is none.</summary>
    public static async Task<string?> FirstUnsafeNameAsync(IEnumerable<string> par2Files, CancellationToken cancellationToken)
    {
        foreach (var path in par2Files)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            await foreach (var name in NamesAsync(stream, cancellationToken))
            {
                if (name is null || !IsPlainName(name))
                {
                    return name ?? "(a name that is not text)";
                }
            }
        }

        return null;
    }

    /// <summary>Every file name in the stream's description packets; null for one that cannot be read as a name.</summary>
    public static async IAsyncEnumerable<string?> NamesAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int window = 1 << 20;
        var buffer = new byte[window + HeaderBytes + DescriptionFields + MaxNameBytes];
        var filled = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancellationToken);
            filled += read;
            var end = read == 0 ? filled : Math.Max(0, filled - (HeaderBytes + DescriptionFields + MaxNameBytes));
            var offset = 0;
            while (offset < end)
            {
                // Searched to the end of what is buffered, not to `end`: a magic that starts just before
                // `end` runs past it, and the next pass starts at `end`, so it would be seen by neither.
                // A hit at or after `end` is left for the next pass, which still holds its bytes.
                var found = buffer.AsSpan(offset, filled - offset).IndexOf(Magic);
                if (found < 0 || offset + found >= end)
                {
                    break;
                }

                var at = offset + found;
                if (Describe(buffer.AsSpan(at, filled - at)) is { } description)
                {
                    yield return description.Name;
                }

                offset = at + 1;
            }

            if (read == 0)
            {
                yield break;
            }

            // Keep the bytes a packet starting near the end could still need, and read on.
            var keep = filled - end;
            Buffer.BlockCopy(buffer, end, buffer, 0, keep);
            filled = keep;
        }
    }

    private sealed record Description(string? Name);

    private static Description? Describe(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderBytes || !packet.Slice(48, 16).SequenceEqual(FileDescription))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt64LittleEndian(packet.Slice(8, 8));
        if (length < HeaderBytes + DescriptionFields || length > HeaderBytes + DescriptionFields + MaxNameBytes)
        {
            // Too short to hold a name, or longer than any name this checks: the latter is refused as
            // a name that is not a file name rather than skipped.
            return length > HeaderBytes + DescriptionFields + MaxNameBytes ? new Description(null) : null;
        }

        var available = Math.Min((int)length, packet.Length);
        var raw = packet.Slice(HeaderBytes + DescriptionFields, available - HeaderBytes - DescriptionFields);
        var trimmed = raw.TrimEnd((byte)0);
        try
        {
            return new Description(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(trimmed));
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8. The set may still be a fine one in an older encoding, but a name this module
            // cannot read is not one it can vouch for.
            return new Description(null);
        }
    }
}
