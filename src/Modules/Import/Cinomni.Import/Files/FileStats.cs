using System.Runtime.InteropServices;

namespace Cinomni.Import.Files;

internal enum FileStatOutcome
{
    Found = 1,

    /// <summary>The filesystem answered, and there is nothing at that path.</summary>
    Gone = 2,

    /// <summary>
    /// It could not be asked: no permission along the way, an I/O error, a mount that does not answer.
    /// Never to be read as "gone".
    /// </summary>
    Unknown = 3,
}

internal enum FileStatKind
{
    File = 1,
    Directory = 2,
    Link = 3,

    /// <summary>A pipe, a socket or a device: something that must not even be opened.</summary>
    Other = 4,
}

/// <param name="ChangedAt">
/// When the file itself last changed in any way, being linked under another name included. A hardlinked
/// import keeps the time its content was written, which may be years ago; this is when it landed.
/// </param>
/// <param name="Number">The inode, or null where the platform numbers no files.</param>
internal readonly record struct FileStat(
    FileStatKind Kind,
    long Size,
    DateTimeOffset ModifiedAt,
    DateTimeOffset ChangedAt,
    ulong Device,
    ulong? Number);

/// <summary>
/// What the filesystem keeps about a path, read in one call and without opening anything.
/// <para>
/// It exists because the difference between "there is no such file" and "I could not look" decides
/// whether a library file is missing, and <see cref="File.Exists(string?)"/> answers false to both.
/// </para>
/// </summary>
internal static class FileStats
{
    /// <summary>The current directory, for a path-based <c>statx</c> that resolves relative paths itself.</summary>
    private const int AtFdCwd = -100;

    private const int AtSymlinkNoFollow = 0x100;

    /// <summary><c>STATX_BASIC_STATS</c>: type, size, times and inode, which one ordinary stat reads anyway.</summary>
    private const uint StatxBasicStats = 0x0000_07ff;
    private const uint StatxIno = 0x0000_0100;

    /// <summary>
    /// Offsets into <c>struct statx</c>, whose layout the kernel fixes identically on every architecture —
    /// which is exactly why it is used here instead of <c>stat</c>, whose layout is per-architecture.
    /// </summary>
    private const int MaskOffset = 0;
    private const int ModeOffset = 28;
    private const int InoOffset = 32;
    private const int SizeOffset = 40;
    private const int ChangedOffset = 96;
    private const int ModifiedOffset = 112;
    private const int DeviceMajorOffset = 136;
    private const int DeviceMinorOffset = 140;

    /// <summary>Room for every field of <c>struct statx</c> plus the spares it reserves for growth.</summary>
    private const int BufferBytes = 256;

    private const int FileTypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int RegularType = 0x8000;
    private const int LinkType = 0xA000;

    private const int NoSuchEntry = 2;
    private const int NotADirectory = 20;

    /// <summary>The largest time a <see cref="DateTimeOffset"/> can hold, and so can be stored.</summary>
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();

    public static FileStatOutcome TryRead(string path, bool followLinks, out FileStat stat)
    {
        stat = default;
        if (!OperatingSystem.IsLinux())
        {
            return Portable(path, followLinks, out stat);
        }

        var buffer = new byte[BufferBytes];
        try
        {
            if (Statx(AtFdCwd, path, followLinks ? 0 : AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
            {
                return Marshal.GetLastWin32Error() is NoSuchEntry or NotADirectory
                    ? FileStatOutcome.Gone
                    : FileStatOutcome.Unknown;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // A C library without statx: the portable answer, which carries no identity.
            return Portable(path, followLinks, out stat);
        }

        var kind = (BitConverter.ToUInt16(buffer, ModeOffset) & FileTypeMask) switch
        {
            RegularType => FileStatKind.File,
            DirectoryType => FileStatKind.Directory,
            LinkType => FileStatKind.Link,
            _ => FileStatKind.Other,
        };

        // The kernel answers with the fields it actually filled in, and is entitled to fill in fewer.
        ulong? number = (BitConverter.ToUInt32(buffer, MaskOffset) & StatxIno) != 0
            ? BitConverter.ToUInt64(buffer, InoOffset)
            : null;
        var device = ((ulong)BitConverter.ToUInt32(buffer, DeviceMajorOffset) << 32)
            | BitConverter.ToUInt32(buffer, DeviceMinorOffset);

        stat = new FileStat(
            kind,
            BitConverter.ToInt64(buffer, SizeOffset),
            TimeAt(buffer, ModifiedOffset),
            TimeAt(buffer, ChangedOffset),
            device,
            number);
        return FileStatOutcome.Found;
    }

    /// <summary>
    /// A file's time to the microsecond, which is what the database keeps: comparing a finer one with the
    /// stored one would call every file changed. A clock that is absurdly wrong is clamped, not an error.
    /// </summary>
    private static DateTimeOffset TimeAt(byte[] buffer, int offset)
    {
        var seconds = Math.Clamp(BitConverter.ToInt64(buffer, offset), MinUnixSeconds, MaxUnixSeconds - 1);
        var nanoseconds = Math.Min(BitConverter.ToUInt32(buffer, offset + sizeof(long)), 999_999_999);
        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 1000 * TimeSpan.TicksPerMicrosecond);
    }

    /// <summary>What the framework itself can say, for a development machine that is not Linux.</summary>
    private static FileStatOutcome Portable(string path, bool followLinks, out FileStat stat)
    {
        stat = default;
        try
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!entry.Exists)
            {
                return FileStatOutcome.Gone;
            }

            var isLink = !followLinks && entry.LinkTarget is not null;
            var kind = isLink ? FileStatKind.Link : entry is DirectoryInfo ? FileStatKind.Directory : FileStatKind.File;
            var modified = new DateTimeOffset(entry.LastWriteTimeUtc);
            modified = modified.AddTicks(-(modified.Ticks % TimeSpan.TicksPerMicrosecond));
            stat = new FileStat(
                kind,
                entry is FileInfo file ? file.Length : 0,
                modified,
                ChangedAt: modified,
                Device: 0,
                Number: null);
            return FileStatOutcome.Found;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException)
        {
            return FileStatOutcome.Unknown;
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);
}
