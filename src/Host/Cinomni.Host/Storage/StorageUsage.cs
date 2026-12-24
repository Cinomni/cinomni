using Cinomni.Host.Health;
using Cinomni.Import.Files;
using Cinomni.Kernel.Storage;

namespace Cinomni.Host.Storage;

/// <summary>What Cinomni itself takes inside one area.</summary>
/// <param name="LogicalBytes">The sum of the file sizes, as a file manager would add them up.</param>
/// <param name="PhysicalBytes">The same, counting a file hard-linked into two places once.</param>
/// <param name="Files">How many files.</param>
internal sealed record AreaUsage(long LogicalBytes, long PhysicalBytes, int Files);

/// <summary>What the recycle folder holds, including how much of it is space no other name holds.</summary>
internal sealed record RecycleUsage(bool Present, int Files, long LogicalBytes, long PhysicalBytes);

/// <summary>The outcome of one walk over the storage areas.</summary>
/// <param name="StartedAt">When the walk began.</param>
/// <param name="CompletedAt">When it ended.</param>
/// <param name="Complete">Whether it saw everything. A walk that ran out of time says so instead of passing a partial sum off as the whole.</param>
/// <param name="HardlinksDetected">Whether this platform could tell that two names are one file.</param>
/// <param name="Areas">Usage by area; an area whose root is not part of this installation is absent.</param>
/// <param name="Recycle">The recycle folder, which is part of the library volume but is reported on its own.</param>
/// <param name="PreparedCopies">How many prepared copies are on disk.</param>
internal sealed record StorageUsageSnapshot(
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    bool Complete,
    bool HardlinksDetected,
    IReadOnlyDictionary<StorageArea, AreaUsage> Areas,
    RecycleUsage Recycle,
    int PreparedCopies);

/// <summary>
/// Walks the storage areas and adds up what Cinomni itself holds in them, off the request path.
/// <para>
/// A walk is bounded by a time budget and can be cancelled; one that runs out of time returns what it saw
/// and says it is incomplete. A file hard-linked into staging and the library is counted once in the
/// physical figure, which is what the disk actually holds: the walk visits the library, then the recycle
/// folder, then the other areas, and remembers the identity of every file it has counted.
/// </para>
/// </summary>
internal static class StorageUsageScanner
{
    /// <summary>The order the areas are visited in, which decides which of two names for a file is the one counted.</summary>
    private static readonly StorageArea[] Order =
        [StorageArea.Library, StorageArea.Staging, StorageArea.Transcodes, StorageArea.Prepared, StorageArea.Backups];

    public static StorageUsageSnapshot Scan(
        IReadOnlyDictionary<StorageArea, string> roots,
        string? recycleRoot,
        TimeProvider clock,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var startedAt = clock.GetUtcNow();
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        var seen = new HashSet<Hardlinks.FileIdentity>();
        var identityWorks = true;
        var complete = true;

        var areas = new Dictionary<StorageArea, AreaUsage>();
        var recycle = new AreaUsage(0, 0, 0);
        var recyclePresent = false;

        foreach (var area in Order)
        {
            if (!roots.TryGetValue(area, out var root))
            {
                continue;
            }

            // The recycle folder sits inside the library volume. It is counted on its own so that it can be
            // shown and emptied, and the library figure leaves it out so nothing is added up twice.
            areas[area] = Walk(root, area == StorageArea.Library ? recycleRoot : null);

            if (area == StorageArea.Library && recycleRoot is not null && Directory.Exists(recycleRoot))
            {
                recyclePresent = true;
                recycle = Walk(recycleRoot, excluded: null);
            }
        }

        return new StorageUsageSnapshot(
            startedAt,
            clock.GetUtcNow(),
            complete,
            identityWorks,
            areas,
            new RecycleUsage(recyclePresent, recycle.Files, recycle.LogicalBytes, recycle.PhysicalBytes),
            roots.TryGetValue(StorageArea.Prepared, out var prepared) ? CountDirectories(prepared) : 0);

        AreaUsage Walk(string root, string? excluded)
        {
            long logical = 0;
            long physical = 0;
            var files = 0;

            if (!Directory.Exists(root))
            {
                return new AreaUsage(0, 0, 0);
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };

            try
            {
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (Environment.TickCount64 > deadline)
                    {
                        complete = false;
                        break;
                    }

                    if (excluded is not null
                        && file.FullName.StartsWith(excluded + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var length = file.Length;
                    logical += length;
                    files++;

                    var identity = Hardlinks.Identify(file.FullName);
                    if (identity is null)
                    {
                        identityWorks = false;
                        physical += length;
                    }
                    else if (seen.Add(identity.Value))
                    {
                        physical += length;
                    }
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A directory that vanished mid-walk. What was added up stays; the walk is not complete.
                complete = false;
            }

            return new AreaUsage(logical, physical, files);
        }
    }

    private static int CountDirectories(string root)
    {
        try
        {
            return Directory.Exists(root) ? Directory.EnumerateDirectories(root).Count() : 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
