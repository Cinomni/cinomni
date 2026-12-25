using Cinomni.Import.Contracts;

namespace Cinomni.Import.Persistence;

/// <summary>
/// What one scan left out for one reason: how many entries, and the names of the first of them. A folder can
/// hold a hundred thousand pictures and notes, so the total is exact and the names are only as many as a person reads.
/// </summary>
public sealed class LibraryScanSkip
{
    /// <summary>How many names are kept for each reason of a scan.</summary>
    public const int PathsKept = 50;

    /// <summary>The longest name kept. A longer one loses its beginning, never the file name at its end.</summary>
    public const int PathMaxLength = 500;

    public Guid ScanId { get; init; }

    public LibrarySkipReason Reason { get; init; }

    public int Total { get; private set; }

    /// <summary>Relative to the folder, in the order the scan met them.</summary>
    public string[] Paths { get; private set; } = [];

    public void Add(SkippedNames names)
    {
        Total += names.Total;
        Paths = [.. Paths, .. names.Paths.Take(PathsKept - Paths.Length)];
    }
}

/// <summary>What a batch of a scan left out for one reason, before it is saved.</summary>
public sealed class SkippedNames
{
    private const string Shortened = "…";

    private readonly List<string> _paths = [];

    public int Total { get; private set; }

    public IReadOnlyList<string> Paths => _paths;

    public void Add(string relativePath)
    {
        Total++;
        if (_paths.Count < LibraryScanSkip.PathsKept)
        {
            _paths.Add(Shorten(relativePath));
        }
    }

    public SkippedNames Copy()
    {
        var copy = new SkippedNames { Total = Total };
        copy._paths.AddRange(_paths);
        return copy;
    }

    private static string Shorten(string path)
    {
        if (path.Length <= LibraryScanSkip.PathMaxLength)
        {
            return path;
        }

        // Never through the middle of a surrogate pair: half of one is not text PostgreSQL accepts.
        var start = path.Length - LibraryScanSkip.PathMaxLength + Shortened.Length;
        return Shortened + path[(char.IsLowSurrogate(path[start]) ? start + 1 : start)..];
    }
}
