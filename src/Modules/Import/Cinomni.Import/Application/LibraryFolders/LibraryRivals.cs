using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="File">The library file that got there first; null when it is only an asset of the library.</param>
/// <param name="CoversEverything">
/// Whether everything this file holds is already there. When it is not, the file adds something and
/// repeats something, and only a person can say which one to keep.
/// </param>
public sealed record LibraryRival(LibraryFile? File, LibraryDuplicateKind Kind, bool CoversEverything, string Detail);

/// <summary>Finds what the library already has, or is about to have, for the same film or episodes.</summary>
public sealed class LibraryRivals(
    ImportDbContext dbContext,
    ILibraryQuery library,
    TargetResolution resolution,
    ILibraryFileReader reader)
{
    /// <summary>The states in which a file of its title is, or is about to be, the one that plays.</summary>
    private static readonly LibraryFileState[] Holding =
        [LibraryFileState.Matched, LibraryFileState.Adopting, LibraryFileState.Registered];

    /// <summary>
    /// The files that hold the same title, and for a series some of the same episodes, in any folder.
    /// Rows this unit of work has changed and not saved yet count as they are now.
    /// </summary>
    public async Task<IReadOnlyList<LibraryFile>> FilesLikeAsync(
        LibraryFile file, IReadOnlyCollection<LibraryFileState> states, CancellationToken cancellationToken = default)
    {
        if (file.WorkId is null && file.MatchExternalId is null)
        {
            return [];
        }

        var query = dbContext.LibraryFiles.Where(other =>
            other.Id != file.Id
            && states.Contains(other.State)
            && other.Kind == file.Kind
            && ((file.WorkId != null && other.WorkId == file.WorkId)
                || (file.MatchExternalId != null && other.MatchExternalId == file.MatchExternalId && other.MatchProvider == file.MatchProvider)));
        if (file.Kind == LibraryFileKind.Series)
        {
            var episodes = file.EpisodeNumbers;
            var absolutes = file.AbsoluteNumbers;
            var units = file.UnitIds;
            query = query.Where(other =>
                (other.SeasonNumber == file.SeasonNumber && other.EpisodeNumbers.Any(number => episodes.Contains(number)))
                || other.AbsoluteNumbers.Any(number => absolutes.Contains(number))
                || (file.AirDate != null && other.AirDate == file.AirDate)
                || other.UnitIds.Any(unit => units.Contains(unit)));
        }

        var saved = await query.ToListAsync(cancellationToken);
        return
        [
            .. saved.Concat(dbContext.LibraryFiles.Local)
                .Distinct()
                .Where(other => other.Id != file.Id && states.Contains(other.State) && IsSameTitle(file, other) && Shares(file, other))
                .OrderByDescending(other => other.State == LibraryFileState.Registered)
                .ThenByDescending(other => other.State == LibraryFileState.Adopting)
                .ThenBy(other => other.FirstSeenAt)
                .ThenBy(other => other.RelativePath, StringComparer.Ordinal),
        ];
    }

    /// <param name="workHasFiles">
    /// Whether the catalogue says the title already plays. It saves asking the library about each file of
    /// a title that has nothing.
    /// </param>
    /// <param name="registeredOnly">
    /// Whether only files already in the library count. A scan proposes one file per title; adopting asks
    /// who got there first.
    /// </param>
    public async Task<LibraryRival?> FindAsync(
        LibraryFile file, bool workHasFiles, bool registeredOnly = false, CancellationToken cancellationToken = default)
    {
        var files = await FilesLikeAsync(file, registeredOnly ? [LibraryFileState.Registered] : Holding, cancellationToken);
        if (files.Count > 0)
        {
            var first = files[0];
            return new LibraryRival(first, KindOf(file, first), CoversAll(file, files), $"The same as {first.RelativePath}.");
        }

        return workHasFiles && file.WorkId is { } workId ? await FindAssetAsync(file, workId, cancellationToken) : null;
    }

    /// <summary>What an import put there and no scan has recorded as a file yet.</summary>
    private async Task<LibraryRival?> FindAssetAsync(LibraryFile file, Guid workId, CancellationToken cancellationToken)
    {
        var units = await UnitsOfAsync(file, workId, cancellationToken);
        var held = await AssetsOfAsync(file, units, cancellationToken);
        if (held.Count == 0)
        {
            return null;
        }

        var same = false;
        foreach (var path in held.Select(asset => asset.FullPath))
        {
            var sight = reader.LookAtFile(path);
            same |= sight.Status == LibraryFileStatus.Present
                && sight.Size == file.Size
                && await reader.FingerprintAsync(path, cancellationToken) == file.Fingerprint;
        }

        var covered = held.SelectMany(asset => asset.UnitIds).ToHashSet();
        return new LibraryRival(
            null,
            same ? LibraryDuplicateKind.SameContent : file.Edition is null ? LibraryDuplicateKind.OtherQuality : LibraryDuplicateKind.OtherEdition,
            units.All(covered.Contains),
            "The library already plays it from another file.");
    }

    /// <summary>What the library plays now for any of <paramref name="units"/>, other than this file.</summary>
    public async Task<IReadOnlyList<TrackedMediaFile>> AssetsOfAsync(
        LibraryFile file, IReadOnlyList<Guid> units, CancellationToken cancellationToken = default)
    {
        if (units.Count == 0)
        {
            return [];
        }

        var assets = (await library.GetByUnitsAsync(units, cancellationToken))
            .Where(asset => asset.State == MediaAssetState.Active && asset.Id.Value != file.AssetId)
            .Select(asset => asset.Id.Value)
            .Distinct()
            .ToList();
        if (assets.Count == 0)
        {
            return [];
        }

        // What the library has at the very path of this file is this file, under the asset it had before an
        // administrator corrected it. The library lets go of that one a moment later.
        var root = await dbContext.LibraryRoots.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == file.RootId, cancellationToken);
        var own = root?.FullPathOf(file.RelativePath);
        var held = await library.FindFilesOfAssetsAsync(assets, cancellationToken);
        return [.. held.Where(asset => !string.Equals(asset.FullPath, own, StringComparison.Ordinal))];
    }

    /// <summary>The catalogue units a file holds; empty when its episodes are not known there.</summary>
    public async Task<IReadOnlyList<Guid>> UnitsOfAsync(LibraryFile file, Guid workId, CancellationToken cancellationToken = default)
    {
        if (file.Kind == LibraryFileKind.Movie)
        {
            return [workId];
        }

        var numbering = new EpisodeFileNumbering(file.SeasonNumber, file.EpisodeNumbers, file.AbsoluteNumbers, file.AirDate);
        var resolved = await resolution.ResolveNumberingAsync(workId, file.RelativePath, numbering, [], cancellationToken);

        if (file.EpisodeNumbers.Length == 0)
        {
            return resolved.UnitIds.Count < file.AbsoluteNumbers.Length ? [] : resolved.UnitIds;
        }

        // Several numbers are resolved as the range they span: an episode inside it that this file does not
        // name is dropped, and one it names that does not exist makes the whole file unresolved, because
        // the file holds it and leaving it out in silence would lose it.
        var units = resolved.UnitIds
            .Zip(resolved.EpisodeNumbers)
            .Where(unit => file.EpisodeNumbers.Contains(unit.Second))
            .Select(unit => unit.First)
            .ToList();
        return units.Count < file.EpisodeNumbers.Distinct().Count() ? [] : units;
    }

    private static bool IsSameTitle(LibraryFile file, LibraryFile other) =>
        file.Kind == other.Kind
        && ((file.WorkId is not null && file.WorkId == other.WorkId)
            || (file.MatchExternalId is not null && file.MatchExternalId == other.MatchExternalId && file.MatchProvider == other.MatchProvider));

    private static bool Shares(LibraryFile file, LibraryFile other) =>
        file.Kind == LibraryFileKind.Movie || UnitKeys(file).Overlaps(UnitKeys(other)) || file.UnitIds.Intersect(other.UnitIds).Any();

    /// <summary>Whether two files hold exactly the same film or episodes, so that one can stand in for the other.</summary>
    internal static bool HoldsTheSame(LibraryFile file, LibraryFile other) =>
        file.Kind == LibraryFileKind.Movie
        || (UnitKeys(file).Count > 0 && UnitKeys(file).SetEquals(UnitKeys(other)))
        || (file.UnitIds.Length > 0 && file.UnitIds.ToHashSet().SetEquals(other.UnitIds));

    private static bool CoversAll(LibraryFile file, IEnumerable<LibraryFile> others)
    {
        if (file.Kind == LibraryFileKind.Movie)
        {
            return true;
        }

        var held = others.ToList();
        return UnitKeys(file).IsSubsetOf(held.SelectMany(UnitKeys))
            || (file.UnitIds.Length > 0 && file.UnitIds.All(unit => held.Any(other => other.UnitIds.Contains(unit))));
    }

    /// <summary>The episodes of a file as its name numbers them.</summary>
    private static HashSet<string> UnitKeys(LibraryFile file)
    {
        HashSet<string> keys =
        [
            .. file.EpisodeNumbers.Select(number => $"{file.SeasonNumber}x{number}"),
            .. file.AbsoluteNumbers.Select(number => $"#{number}"),
        ];
        if (file.AirDate is { } date)
        {
            keys.Add($"{date:yyyy-MM-dd}");
        }

        return keys;
    }

    internal static LibraryDuplicateKind KindOf(LibraryFile file, LibraryFile other)
    {
        if (file.Fingerprint is not null && file.Fingerprint == other.Fingerprint)
        {
            return LibraryDuplicateKind.SameContent;
        }

        if (file.Kind == LibraryFileKind.Series && !UnitKeys(file).SetEquals(UnitKeys(other)) && !file.UnitIds.ToHashSet().SetEquals(other.UnitIds))
        {
            return LibraryDuplicateKind.OtherEpisodes;
        }

        return LibraryTitles.KeyOf(file.Edition) == LibraryTitles.KeyOf(other.Edition)
            ? LibraryDuplicateKind.OtherQuality
            : LibraryDuplicateKind.OtherEdition;
    }
}
