using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application;

/// <param name="Path">Where it landed. A name repaired or a library moved since leaves this as it was.</param>
/// <param name="AssetId">What it was registered as.</param>
/// <param name="Fingerprint">What was in it.</param>
/// <param name="WorkId">The title it was imported for.</param>
/// <param name="At">When it landed, or about when for one that an earlier version wrote down.</param>
public sealed record LandedFile(string Path, Guid AssetId, string Fingerprint, Guid WorkId, DateTimeOffset At);

/// <param name="Path">Where the file was.</param>
/// <param name="At">When the import landed that replaced it.</param>
/// <param name="IsForItsPlace">
/// Whether it was set aside for that import to land in its place, and not because it landed somewhere else.
/// </param>
public sealed record SetAsideFile(string Path, DateTimeOffset At, bool IsForItsPlace = false);

/// <summary>
/// What imports have put in the library, by their own account of each landing. It is what tells a file that
/// Cinomni put somewhere from another one that took its place since: the two have the same path, and only the
/// content says which of them it is.
/// </summary>
public sealed class LandedFiles(ImportDbContext dbContext, IImportFileSystem fileSystem)
{
    /// <summary>The states of an import that may have landed a file and not have written it down yet.</summary>
    private static readonly ImportJobState[] UnderWay =
    [
        ImportJobState.Pending, ImportJobState.Matching, ImportJobState.Deciding, ImportJobState.Operating, ImportJobState.Probing,
    ];

    /// <summary>The files on record as landed, whatever became of them since.</summary>
    private IQueryable<ImportFileMatch> Landed => dbContext.Matches.AsNoTracking()
        .Where(match => match.State == ImportFileMatchState.Operated
            || match.State == ImportFileMatchState.Probed
            || match.State == ImportFileMatchState.Registered);

    /// <summary>
    /// Every file that landed at one of <paramref name="paths"/>, or where one of <paramref name="assetIds"/>
    /// landed: only the last one that did can be there still.
    /// </summary>
    public async Task<LandedRecord> ReadAsync(
        IReadOnlyCollection<string> paths, IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken = default)
    {
        var elsewhere = assetIds.Count == 0
            ? []
            : await Landed
                .Where(match => match.TargetPath != null && assetIds.Contains(match.AssetId))
                .Select(match => match.TargetPath!)
                .ToListAsync(cancellationToken);
        List<string> places = [.. paths.Union(elsewhere)];
        var landings = await Landed
            .Where(match => match.Hash != null && match.TargetPath != null && places.Contains(match.TargetPath))
            .Join(
                dbContext.Jobs,
                match => match.ImportJobId,
                job => job.Id,
                (match, job) => new LandedFile(match.TargetPath!, match.AssetId, match.Hash!, job.WorkId, match.LandedAt ?? job.CreatedAt))
            .ToListAsync(cancellationToken);
        return new LandedRecord(landings, await ReadSetAsideAsync(places, cancellationToken));
    }

    /// <summary>
    /// Whether an import for <paramref name="workId"/> landed what is at <paramref name="path"/> now, the
    /// attempts included that ended before they could write it down. Null when no landing is on record for the
    /// path or for the assets, which says nothing.
    /// </summary>
    public async Task<bool?> IsLandedAsync(
        string path, IReadOnlyCollection<Guid> assetIds, Guid workId, string fingerprint, CancellationToken cancellationToken = default)
    {
        var record = await ReadAsync([path], assetIds, cancellationToken);
        var isLanded = record.Holds(path, assetIds, fingerprint);
        return isLanded == true || await IsFromImportUnderWayAsync(path, workId, fingerprint, cancellationToken) ? true : isLanded;
    }

    /// <summary>The contents that imports for a title have landed, wherever those files are now.</summary>
    public async Task<IReadOnlySet<string>> FindContentsAsync(Guid workId, CancellationToken cancellationToken = default) =>
        (await Landed
            .Where(match => match.Hash != null && dbContext.Jobs.Any(job => job.Id == match.ImportJobId && job.WorkId == workId))
            .Select(match => match.Hash!)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Those of <paramref name="workIds"/> with an import that has not ended. It writes down what it landed
    /// when it ends, so until then a file of such a title may be there without a word about it.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> FindWorksUnderWayAsync(
        IReadOnlyCollection<Guid> workIds, CancellationToken cancellationToken = default) =>
        workIds.Count == 0
            ? new HashSet<Guid>()
            : (await dbContext.Jobs
                .AsNoTracking()
                .Where(job => workIds.Contains(job.WorkId) && UnderWay.Contains(job.State))
                .Select(job => job.WorkId)
                .Distinct()
                .ToListAsync(cancellationToken)).ToHashSet();

    /// <summary>
    /// The files moved to the recycle folder from one of <paramref name="paths"/>: those a better one had
    /// replaced from another place, and those that made room for one. A move of the second kind is written
    /// down with the file of the download it was for.
    /// </summary>
    private async Task<List<SetAsideFile>> ReadSetAsideAsync(List<string> paths, CancellationToken cancellationToken)
    {
        var madeRoom = await Landed
            .Where(match => match.TargetPath != null && paths.Contains(match.TargetPath)
                && dbContext.Operations.Any(operation => operation.ImportJobId == match.ImportJobId
                    && operation.Type == FileOperationType.Recycle && operation.Verified && operation.FromPath == match.SourcePath))
            .Join(
                dbContext.Jobs,
                match => match.ImportJobId,
                job => job.Id,
                (match, job) => new SetAsideFile(match.TargetPath!, match.LandedAt ?? job.CreatedAt, true))
            .ToListAsync(cancellationToken);
        var moves = await dbContext.Operations.AsNoTracking()
            .Where(operation => operation.Type == FileOperationType.Recycle && operation.Verified && paths.Contains(operation.FromPath))
            .Select(operation => new { operation.FromPath, operation.ImportJobId })
            .ToListAsync(cancellationToken);
        if (moves.Count == 0)
        {
            return madeRoom;
        }

        var jobs = moves.Select(move => move.ImportJobId).Distinct().ToList();
        var landedAt = (await Landed
                .Where(match => jobs.Contains(match.ImportJobId))
                .Join(dbContext.Jobs, match => match.ImportJobId, job => job.Id, (match, job) => new { job.Id, At = match.LandedAt ?? job.CreatedAt })
                .ToListAsync(cancellationToken))
            .ToLookup(landing => landing.Id, landing => landing.At);
        return [.. madeRoom, .. moves.Where(move => landedAt.Contains(move.ImportJobId))
            .Select(move => new SetAsideFile(move.FromPath, landedAt[move.ImportJobId].Max()))];
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> is one of a download that an import for the title is not
    /// finished with: cut short between putting a file in its place and saying so, it left no other trace. An
    /// import that ended or was given up has said all it will ever say, and so has one about a file it has
    /// written down as landed.
    /// </summary>
    private async Task<bool> IsFromImportUnderWayAsync(
        string path, Guid workId, string fingerprint, CancellationToken cancellationToken)
    {
        if (workId == Guid.Empty)
        {
            return false;
        }

        var jobs = await dbContext.Jobs
            .AsNoTracking()
            .Include(job => job.Matches)
            .Where(job => job.WorkId == workId && UnderWay.Contains(job.State))
            .ToListAsync(cancellationToken);
        foreach (var job in jobs)
        {
            if (await HasYetToWriteDownAsync(job, path, fingerprint, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> HasYetToWriteDownAsync(ImportJob job, string path, string fingerprint, CancellationToken cancellationToken)
    {
        var known = job.Matches.ToDictionary(match => match.SourcePath, StringComparer.Ordinal);
        try
        {
            var size = fileSystem.GetSize(path);
            foreach (var file in fileSystem.EnumerateFiles(job.SourcePath).Where(file => file.Size == size))
            {
                var isOnRecord = known.TryGetValue(file.Path, out var match)
                    && (match.IsSettled || (match.Hash is not null && match.Hash != fingerprint));
                if (!isOnRecord && await fileSystem.ComputeFingerprintAsync(file.Path, cancellationToken) == fingerprint)
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A download that cannot be read proves nothing about the library.
        }

        return false;
    }
}

/// <summary>The landings <see cref="LandedFiles"/> found, and what they say about one file.</summary>
public sealed class LandedRecord(IReadOnlyList<LandedFile> landings, IReadOnlyList<SetAsideFile> setAside)
{
    public IReadOnlyList<LandedFile> Landings => landings;

    /// <summary>
    /// Whether <paramref name="fingerprint"/> is the content the last import put at <paramref name="path"/>, or
    /// where one of <paramref name="assetIds"/> landed, wherever that file is now. An earlier one was replaced
    /// there, unless it had another name by then, and one that was set aside is not there either: whoever has
    /// such a file in the library put it back, and it is theirs. Null when no landing is on record for either,
    /// which says nothing.
    /// </summary>
    public bool? Holds(string path, IReadOnlyCollection<Guid> assetIds, string fingerprint)
    {
        var known = landings.Where(landing => landing.Path == path || assetIds.Contains(landing.AssetId)).ToList();
        return known.Count == 0
            ? null
            : known.Any(landing => landing.Fingerprint == fingerprint
                && (IsTheLastThere(landing) || HadLeft(landing, path, assetIds)) && !WasSetAside(landing, path));
    }

    private bool IsTheLastThere(LandedFile landing) => !LandedThereAfter(landing).Any();

    /// <summary>
    /// Whether the file was under its other name when the next one landed where it had been: the library knows
    /// it by that name, and nothing had to make room. When it knows the next one by that name too, the whole
    /// library was moved, and the one replaced the other as ever.
    /// </summary>
    private bool HadLeft(LandedFile landing, string path, IReadOnlyCollection<Guid> assetIds) =>
        landing.Path != path && assetIds.Contains(landing.AssetId)
        && !LandedThereAfter(landing).Any(other => assetIds.Contains(other.AssetId))
        && !setAside.Any(file => file.IsForItsPlace && file.Path == landing.Path && file.At > landing.At);

    private IEnumerable<LandedFile> LandedThereAfter(LandedFile landing) =>
        landings.Where(other => other.Path == landing.Path && other.At > landing.At);

    private bool WasSetAside(LandedFile landing, string path) =>
        setAside.Any(file => !file.IsForItsPlace && (file.Path == landing.Path || file.Path == path) && file.At >= landing.At);
}
