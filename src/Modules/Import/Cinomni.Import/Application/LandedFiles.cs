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
/// <param name="ContentWrittenAt">When what was in it had been written; null when nobody wrote that down.</param>
public sealed record LandedFile(
    string Path, Guid AssetId, string Fingerprint, Guid WorkId, DateTimeOffset At, DateTimeOffset? ContentWrittenAt = null)
{
    /// <summary>What a filesystem may round a time to, and what the database cuts off it.</summary>
    internal static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>How far the clock of a file server may be from the one the landing was written down with.</summary>
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether <paramref name="content"/> is what landed. The fingerprint has to be the same, and the time it
    /// was written too: whoever writes over a film behind its beginning leaves the fingerprint and not the
    /// time. Where an earlier version did not write that time down, content written after the landing is not
    /// what landed, because landing keeps the time the download was written.
    /// </summary>
    public bool Is(FileContent content) =>
        Fingerprint == content.Fingerprint
        && (ContentWrittenAt is { } writtenAt
            ? (content.WrittenAt - writtenAt).Duration() <= TimeTolerance
            : content.WrittenAt <= At + ClockTolerance);
}

/// <param name="Path">Where the file was.</param>
/// <param name="At">When the import landed that replaced it, which is before it was set aside.</param>
public sealed record SetAsideFile(string Path, DateTimeOffset At);

/// <param name="Content">What was moved to the recycle folder.</param>
/// <param name="WorkId">The title it was set aside for.</param>
/// <param name="At">When it was moved.</param>
public sealed record SetAsideContent(FileContent Content, Guid WorkId, DateTimeOffset At);

/// <summary>
/// What imports have put in the library, by their own account of each landing. It is what tells a file that
/// Cinomni put somewhere from another one that took its place since: the two have the same path, and only the
/// content says which of them it is.
/// <para>
/// It answers with proof or without. Where nothing is on record nothing is proven, and whoever would delete,
/// move or write over the file has to leave it: it is somebody else's until an import says otherwise.
/// </para>
/// </summary>
public sealed class LandedFiles(ImportDbContext dbContext)
{
    /// <summary>The states of an import that may have landed a file and not have written it down yet.</summary>
    internal static readonly ImportJobState[] UnderWay =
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
                (match, job) => new LandedFile(
                    match.TargetPath!, match.AssetId, match.Hash!, job.WorkId, match.LandedAt ?? job.CreatedAt, match.LandedContentWrittenAt))
            .ToListAsync(cancellationToken);
        return new LandedRecord(
            landings,
            await ReadSetAsideAsync(places, cancellationToken),
            await ReadSetAsideContentsAsync(landings, cancellationToken));
    }

    /// <summary>
    /// Whether an import certainly landed <paramref name="content"/> at <paramref name="path"/>, or where one of
    /// <paramref name="assetIds"/> landed. One that was cut short counts, when it had written down that it was
    /// about to. False says that nothing proves it, and not that somebody else put it there.
    /// </summary>
    /// <param name="playedUntilNow">The asset that was played from there until a better file took over, if one was.</param>
    public async Task<bool> IsLandedAsync(
        string path,
        IReadOnlyCollection<Guid> assetIds,
        FileContent content,
        Guid? playedUntilNow = null,
        CancellationToken cancellationToken = default) =>
        (await ReadAsync([path], assetIds, cancellationToken)).Holds(path, assetIds, content, playedUntilNow)
        || (await FindLandingsUnderWayAsync([path], cancellationToken)).Any(landing => landing.Is(content));

    /// <summary>
    /// The files that imports which have not ended had written down they were about to put at one of
    /// <paramref name="paths"/>. An import that ended or was given up has said all it will ever say.
    /// </summary>
    public async Task<IReadOnlyList<LandedFile>> FindLandingsUnderWayAsync(
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) =>
        paths.Count == 0
            ? []
            : await dbContext.OperationsUnderWay.AsNoTracking()
                .Where(operation => operation.Type != FileOperationType.Recycle && paths.Contains(operation.ToPath))
                .Join(
                    dbContext.Jobs.Where(job => UnderWay.Contains(job.State)),
                    operation => operation.ImportJobId,
                    job => job.Id,
                    (operation, job) => new LandedFile(
                        operation.ToPath, Guid.Empty, operation.Fingerprint, job.WorkId, operation.StartedAt, operation.ContentWrittenAt))
                .ToListAsync(cancellationToken);

    /// <summary>The contents that imports for a title have landed, wherever those files are now.</summary>
    public async Task<IReadOnlySet<string>> FindContentsAsync(Guid workId, CancellationToken cancellationToken = default) =>
        (await Landed
            .Where(match => match.Hash != null && dbContext.Jobs.Any(job => job.Id == match.ImportJobId && job.WorkId == workId))
            .Select(match => match.Hash!)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The moves to the recycle folder of anything that one of <paramref name="landings"/> put in the library,
    /// whatever name the file had by then and has now.
    /// </summary>
    private async Task<List<SetAsideContent>> ReadSetAsideContentsAsync(
        List<LandedFile> landings, CancellationToken cancellationToken)
    {
        var fingerprints = landings.Select(landing => landing.Fingerprint).Distinct().ToList();
        return fingerprints.Count == 0
            ? []
            : await dbContext.Operations.AsNoTracking()
                .Where(operation => operation.Type == FileOperationType.Recycle && operation.Verified
                    && operation.RecycledAt != null && operation.ContentWrittenAt != null
                    && operation.Fingerprint != null && fingerprints.Contains(operation.Fingerprint))
                .Join(
                    dbContext.Jobs,
                    operation => operation.ImportJobId,
                    job => job.Id,
                    (operation, job) => new SetAsideContent(
                        new FileContent(operation.Fingerprint!, operation.ContentWrittenAt!.Value), job.WorkId, operation.RecycledAt!.Value))
                .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The files moved to the recycle folder from one of <paramref name="paths"/> because a better one had
    /// landed under another name. One set aside to make room for a landing on its own path is not among them:
    /// there the landing itself says that whatever was there before is gone.
    /// </summary>
    private async Task<List<SetAsideFile>> ReadSetAsideAsync(List<string> paths, CancellationToken cancellationToken)
    {
        var moves = await dbContext.Operations.AsNoTracking()
            .Where(operation => operation.Type == FileOperationType.Recycle && operation.Verified && paths.Contains(operation.FromPath)
                && !Landed.Any(match => match.ImportJobId == operation.ImportJobId && match.TargetPath == operation.FromPath))
            .Select(operation => new { operation.FromPath, operation.ImportJobId })
            .ToListAsync(cancellationToken);
        if (moves.Count == 0)
        {
            return [];
        }

        var jobs = moves.Select(move => move.ImportJobId).Distinct().ToList();
        var landedAt = (await Landed
                .Where(match => jobs.Contains(match.ImportJobId))
                .Join(dbContext.Jobs, match => match.ImportJobId, job => job.Id, (match, job) => new { job.Id, At = match.LandedAt ?? job.CreatedAt })
                .ToListAsync(cancellationToken))
            .ToLookup(landing => landing.Id, landing => landing.At);
        return [.. moves.Where(move => landedAt.Contains(move.ImportJobId))
            .Select(move => new SetAsideFile(move.FromPath, landedAt[move.ImportJobId].Max()))];
    }
}

/// <summary>The landings <see cref="LandedFiles"/> found, and what they say about one file.</summary>
public sealed class LandedRecord(
    IReadOnlyList<LandedFile> landings, IReadOnlyList<SetAsideFile> setAside, IReadOnlyList<SetAsideContent>? setAsideContents = null)
{
    public IReadOnlyList<LandedFile> Landings => landings;

    /// <summary>
    /// Whether <paramref name="content"/> is what the last import put at <paramref name="path"/>, or where one
    /// of <paramref name="assetIds"/> landed, wherever that file is now. An earlier one was replaced there, and
    /// one that was set aside is not there either: whoever has such a file in the library put it back, and it is
    /// theirs. False as well when no landing is on record for either: then nothing proves that it is.
    /// </summary>
    /// <param name="playedUntilNow">
    /// The asset that was played from <paramref name="path"/> until a better file took over. Its file had another
    /// name by the time the next one landed where it had been, so that one did not replace it there.
    /// </param>
    public bool Holds(string path, IReadOnlyCollection<Guid> assetIds, FileContent content, Guid? playedUntilNow = null) =>
        landings
            .Where(landing => landing.Path == path || assetIds.Contains(landing.AssetId))
            .Any(landing => landing.Is(content)
                && (IsTheLastThere(landing) || (landing.AssetId == playedUntilNow && landing.Path != path))
                && !HasLandedSinceAt(path, landing)
                && !WasSetAside(landing, path));

    private bool IsTheLastThere(LandedFile landing) =>
        !landings.Any(other => other.Path == landing.Path && other.At > landing.At);

    /// <summary>Whatever a later import put where the file is now, the older one was not there any more by then.</summary>
    private bool HasLandedSinceAt(string path, LandedFile landing) =>
        landings.Any(other => other.Path == path && other.At > landing.At);

    private bool WasSetAside(LandedFile landing, string path) =>
        setAside.Any(file => (file.Path == landing.Path || file.Path == path) && file.At >= landing.At)
        || (setAsideContents ?? []).Any(file => file.WorkId == landing.WorkId && file.At > landing.At && landing.Is(file.Content));
}
