using System.Globalization;
using System.Text.RegularExpressions;
using Cinomni.Import.Files;
using Cinomni.Operations.Settings;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application;

/// <summary>One file in the recycle folder, named relative to it. Never an absolute path.</summary>
/// <param name="Name">The file's path inside the recycle folder.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="RecycledAt">
/// When it was set aside: the stamp in its name, or its modification time when it has none, and never before the
/// disk last saw the file change its place.
/// </param>
public sealed record RecycleFile(string Name, long Bytes, DateTimeOffset RecycledAt);

/// <summary>What the recycle folder holds.</summary>
/// <param name="Present">Whether the folder exists.</param>
/// <param name="Files">How many files.</param>
/// <param name="Bytes">Their total size.</param>
/// <param name="OldestAt">When the oldest was set aside.</param>
public sealed record RecycleSummary(bool Present, int Files, long Bytes, DateTimeOffset? OldestAt);

/// <summary>What a purge older than some number of days would remove.</summary>
/// <param name="OlderThanDays">The age asked about.</param>
/// <param name="Files">How many files qualify.</param>
/// <param name="Bytes">Their total size.</param>
/// <param name="OldestAt">When the oldest was set aside.</param>
/// <param name="Names">Up to <see cref="RecycleFolder.PreviewLimit"/> of them, oldest first.</param>
/// <param name="Truncated">Whether more qualify than are listed.</param>
public sealed record RecyclePreview(
    int OlderThanDays,
    int Files,
    long Bytes,
    DateTimeOffset? OldestAt,
    IReadOnlyList<RecycleFile> Names,
    bool Truncated);

/// <summary>What a purge removed.</summary>
public sealed record RecyclePurgeResult(int Removed, long RemovedBytes, int Failed);

/// <summary>
/// The folder where a superseded file is set aside when its replacement takes its path, seen and emptied
/// by an administrator.
/// <para>
/// This is the only code that deletes from the recycle folder, and it is deliberately narrow. The folder
/// is named by <see cref="ImportOptions.RecycleFolderName"/> under the library root, and every path it
/// touches is confined to it with <see cref="PathGuard"/>: a link inside the folder, or a name that
/// resolves outside it, is skipped, never followed. It deletes files only, never a directory, and it
/// never looks at the rest of the library. Nothing runs it unless an administrator asks or has opted into
/// a retention window; the default keeps everything for ever.
/// </para>
/// <para>
/// Age is when a file was set aside. <see cref="LibraryOrganizer.BuildRecyclePath"/> puts that moment in
/// the name, and it is read from there; a file with no such stamp is aged by its modification time. Neither
/// is believed when it says longer ago than the file has been where it is: a name can carry the time an
/// import was opened, and a file somebody moves in keeps the date of its content. The disk knows when the
/// file was last moved, and the later of the two counts. That can only keep a file for longer, as when its
/// other name in the downloads goes, or the folder is copied to another disk.
/// </para>
/// </summary>
public sealed partial class RecycleFolder(ImportOptions options, TimeProvider clock, ILogger<RecycleFolder> logger)
{
    /// <summary>The most names a preview lists. A count and a size say the rest.</summary>
    public const int PreviewLimit = 200;

    /// <summary>The oldest age a caller may ask about: a hundred years, far inside every date calculation.</summary>
    public const int MaxDays = 36_500;

    /// <summary>
    /// When the disk last recorded a change to the file itself: its place, its names, its owner or its content.
    /// Null where the platform does not say.
    /// </summary>
    internal Func<string, DateTimeOffset?> ChangedAt { get; init; } = static path =>
        FileStats.TryRead(path, followLinks: false, out var stat) == FileStatOutcome.Found ? stat.ChangedAt : null;

    /// <summary>
    /// Where the folder is, for the code that has to walk it. It is a private layout, so it never goes
    /// into a response; <c>null</c> when the folder cannot be named safely.
    /// </summary>
    public string? Locate() => Root();

    /// <summary>The summary of the whole folder.</summary>
    public RecycleSummary Summarize(CancellationToken cancellationToken = default)
    {
        if (Root() is not { } root || !Directory.Exists(root))
        {
            return new RecycleSummary(false, 0, 0, null);
        }

        return SummaryOf(Enumerate(root, cancellationToken).ToList());
    }

    /// <summary>
    /// The summary and the preview from one walk of the folder. A caller that wants both must not walk
    /// twice: every file costs a link check, and on a network mount that is the slow part.
    /// </summary>
    public (RecycleSummary Summary, RecyclePreview Preview) Inspect(int olderThanDays, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(olderThanDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(olderThanDays, MaxDays);

        if (Root() is not { } root || !Directory.Exists(root))
        {
            return (new RecycleSummary(false, 0, 0, null), PreviewOf(olderThanDays, []));
        }

        var files = Enumerate(root, cancellationToken).ToList();
        var cutoff = clock.GetUtcNow() - TimeSpan.FromDays(olderThanDays);
        return (SummaryOf(files), PreviewOf(olderThanDays, [.. files.Where(file => file.RecycledAt <= cutoff)]));
    }

    private static RecycleSummary SummaryOf(List<RecycleFile> files) => new(
        true,
        files.Count,
        files.Sum(file => file.Bytes),
        files.Count == 0 ? null : files.Min(file => file.RecycledAt));

    private static RecyclePreview PreviewOf(int olderThanDays, List<RecycleFile> due) => new(
        olderThanDays,
        due.Count,
        due.Sum(file => file.Bytes),
        due.Count == 0 ? null : due.Min(file => file.RecycledAt),
        [.. due.OrderBy(file => file.RecycledAt).ThenBy(file => file.Name, StringComparer.Ordinal).Take(PreviewLimit)],
        due.Count > PreviewLimit);

    /// <summary>What would go if everything set aside more than <paramref name="olderThanDays"/> days ago were removed.</summary>
    public RecyclePreview Preview(int olderThanDays, CancellationToken cancellationToken = default)
    {
        return PreviewOf(olderThanDays, Due(olderThanDays, cancellationToken));
    }

    /// <summary>Removes every file set aside more than <paramref name="olderThanDays"/> days ago. Idempotent.</summary>
    /// <param name="keep">Files that stay whatever their age, because they may still go back to the library.</param>
    public RecyclePurgeResult Purge(
        int olderThanDays, IReadOnlyCollection<string>? keep = null, CancellationToken cancellationToken = default)
    {
        if (Root() is not { } root)
        {
            return new RecyclePurgeResult(0, 0, 0);
        }

        var removed = 0;
        var bytes = 0L;
        var failed = 0;

        foreach (var file in Due(olderThanDays, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Confined again at the moment of deleting, not trusted from the listing a moment ago.
            if (PathGuard.Confine(root, Path.Combine(root, file.Name)) is not { } path || IsLink(path))
            {
                failed++;
                continue;
            }

            if (keep?.Any(kept => string.Equals(Path.GetFullPath(kept), path, PathGuard.Comparison)) == true)
            {
                continue;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed++;
                    bytes += file.Bytes;
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                failed++;
                logger.LogWarning(failure, "A file in the recycle folder could not be removed.");
            }
        }

        logger.LogInformation(
            "Recycle folder purge (older than {Days} days): removed {Removed} files, {Bytes} bytes, {Failed} could not be removed.",
            olderThanDays,
            removed,
            bytes,
            failed);

        return new RecyclePurgeResult(removed, bytes, failed);
    }

    private List<RecycleFile> Due(int olderThanDays, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(olderThanDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(olderThanDays, MaxDays);

        if (Root() is not { } root || !Directory.Exists(root))
        {
            return [];
        }

        var cutoff = clock.GetUtcNow() - TimeSpan.FromDays(olderThanDays);
        return [.. Enumerate(root, cancellationToken).Where(file => file.RecycledAt <= cutoff)];
    }

    /// <summary>
    /// The recycle folder inside the library root, or <c>null</c> when it cannot be named safely: no
    /// library, a folder name that does not sanitise, or a folder that is itself a link.
    /// </summary>
    private string? Root()
    {
        if (string.IsNullOrWhiteSpace(options.LibraryRoot) || string.IsNullOrWhiteSpace(options.RecycleFolderName))
        {
            return null;
        }

        var name = PathGuard.SanitizeName(options.RecycleFolderName, options.MaxSegmentLength);
        var root = PathGuard.Confine(options.LibraryRoot, Path.Combine(options.LibraryRoot, name));

        return root is null || IsLink(root) ? null : root;
    }

    private IEnumerable<RecycleFile> Enumerate(string root, CancellationToken cancellationToken)
    {
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };

        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", enumeration))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Anything that is not provably inside the folder is not listed, so it can never be deleted.
            if (file.LinkTarget is not null || PathGuard.Confine(root, file.FullName) is null)
            {
                continue;
            }

            yield return new RecycleFile(
                Path.GetRelativePath(root, file.FullName),
                file.Length,
                RecycledAt(file));
        }
    }

    private DateTimeOffset RecycledAt(FileInfo file)
    {
        var claimed = ClaimedAt(file);
        return ChangedAt(file.FullName) is { } changed && changed > claimed ? changed : claimed;
    }

    private static DateTimeOffset ClaimedAt(FileInfo file)
    {
        var match = StampedName().Match(file.Name);
        return match.Success
            && DateTimeOffset.TryParseExact(
                match.Groups[1].Value,
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var stamped)
                ? stamped
                : new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
    }

    private static bool IsLink(string path) =>
        new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;

    [GeneratedRegex(@"^(\d{14})-", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex StampedName();
}

/// <summary>
/// The opt-in window after which the recycle folder is emptied by itself. Zero — the default — keeps
/// everything for ever, because a household's only copy of something is not a thing to delete on a
/// timer nobody chose.
/// </summary>
public sealed record RecycleOptions
{
    public static RecycleOptions Default { get; } = new();

    /// <summary>Days a file stays after it was set aside; 0 keeps it until an administrator removes it.</summary>
    public int RetentionDays { get; init; }
}

/// <summary>The settable key behind <see cref="RecycleOptions"/>.</summary>
public static class RecycleSettingDefinitions
{
    public static readonly SettingDefinition RetentionDays = new(
        "storage.recycleRetentionDays",
        SettingKind.Number,
        IsSecret: false,
        "Import:RecycleRetentionDays",
        "0",
        new SettingValidation(Required: true, MinValue: 0, MaxValue: RecycleFolder.MaxDays, MaxLength: 5, Pattern: "^[0-9]+$"));

    public static RecycleOptions Bind(SettingsView view) => new()
    {
        RetentionDays = Math.Clamp(view.GetInt(RetentionDays) ?? 0, 0, RecycleFolder.MaxDays),
    };
}
