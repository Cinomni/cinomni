using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Metadata.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Turns accepted files into library files, title by title: the work first, then for a series its
/// episodes, and then the asset. Each step is saved before the next, so an interruption resumes with the
/// step that was missing.
/// <para>
/// The files themselves are only ever looked at. What reaches the rest of the platform is
/// <see cref="LibraryFileAdopted"/>, never the event of an import.
/// </para>
/// </summary>
public sealed class LibraryAdopter(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    LibraryWorkLinks works,
    LibraryRootRemoval removal,
    LibraryRivals rivals,
    LibraryFileEvents events,
    LibraryFileInspector inspector,
    ILibraryFileReader reader,
    ILibraryQuery library,
    IMetadataQuery metadata,
    LibraryFolderOptions options,
    TimeProvider clock,
    ILogger<LibraryAdopter> logger)
{
    /// <summary>How often a file is tried before a person is told that it does not work.</summary>
    internal const int MaxFaults = 8;

    /// <summary>
    /// How long the episodes of a series may take to reach the catalogue once the provider gave them. The
    /// queue they travel in is shared, and adopting a big library fills it.
    /// </summary>
    private static readonly TimeSpan StructureTimeout = TimeSpan.FromHours(1);

    /// <summary>
    /// How old a series' record may be before an episode it does not have is asked for again instead of
    /// declared unknown.
    /// </summary>
    private static readonly TimeSpan RecordIsRecent = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Does the next piece of work. False when there is none. A series' episodes come before the files
    /// that wait for them, and artwork comes last: a film plays without its poster.
    /// </summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default) =>
        await removal.ProcessNextAsync(cancellationToken)
        || await works.EnrichNextAsync(LibraryFileKind.Series, cancellationToken)
        || await AdoptDueAsync(cancellationToken)
        || await works.EnrichNextAsync(LibraryFileKind.Movie, cancellationToken);

    private async Task<bool> AdoptDueAsync(CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        var now = clock.GetUtcNow();

        // Files of a series whose record is still being fetched are left alone: there is nothing to do
        // about them until it arrives or the provider is given up on.
        var due = await dbContext.LibraryFiles.AsNoTracking()
            .Where(file => file.State == LibraryFileState.Adopting && file.NextAttemptAt <= now
                && !dbContext.LibraryWorks.Any(work => work.WorkId == file.WorkId
                    && work.Kind == LibraryFileKind.Series
                    && work.Enrichment == LibraryEnrichment.Pending)
                && !dbContext.LibraryRoots.Any(root => root.Id == file.RootId && root.RemovalRequestedAt != null))
            .OrderBy(file => file.MatchTitle)
            .ThenBy(file => file.MatchYear)
            .ThenBy(file => file.SeasonNumber)
            .ThenBy(file => file.PathKey)
            .Take(options.BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var title in due.GroupBy(LibraryWorkLinks.KeyOf))
        {
            var ids = title.Select(file => file.Id).ToList();
            try
            {
                await AdoptTitleAsync(ids, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Whatever is wrong with one title is no reason to keep the rest of the library waiting.
                logger.LogError(exception, "Adopting {Title} failed; it is tried again.", title.First().MatchTitle);
                await PostponeAfterFaultAsync(ids, cancellationToken);
            }
        }

        return due.Count > 0;
    }

    private async Task AdoptTitleAsync(List<Guid> ids, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            var files = await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => ids.Contains(file.Id) && file.State == LibraryFileState.Adopting)
                .OrderBy(file => file.SeasonNumber)
                .ThenBy(file => file.RelativePath)
                .ToListAsync(cancellationToken);
            if (files.Count == 0)
            {
                return;
            }

            var linked = await works.EnsureAsync(files[0], cancellationToken);
            dbContext.ChangeTracker.Clear();
            try
            {
                if (linked.IsFailure)
                {
                    await SaveAsync(files, file => file.MarkNeedsReview(LibraryReasons.CatalogRefused, linked.Error.Message), cancellationToken);
                    return;
                }

                await AdoptFilesAsync(files, linked.Value, cancellationToken);
                return;
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // A scan or an administrator changed one of these files meanwhile; they are read again.
            }
        }
    }

    private async Task AdoptFilesAsync(List<LibraryFile> files, LinkedWork linked, CancellationToken cancellationToken)
    {
        var workId = linked.Work.Id.Value;
        var units = new Dictionary<Guid, IReadOnlyList<Guid>>();
        foreach (var file in files)
        {
            units[file.Id] = await rivals.UnitsOfAsync(file, workId, cancellationToken);
        }

        var known = files.Where(file => units[file.Id].Count > 0).ToList();
        var unknown = files.Where(file => units[file.Id].Count == 0).ToList();
        if (unknown.Count > 0)
        {
            await SettleUnknownEpisodesAsync(unknown, linked, cancellationToken);
        }

        if (known.Count == 0)
        {
            return;
        }

        var roots = await dbContext.LibraryRoots.AsNoTracking().ToDictionaryAsync(root => root.Id, cancellationToken);
        var paths = known.ToDictionary(file => file.Id, file => roots[file.RootId].FullPathOf(file.RelativePath));
        var held = (await library.FindFilesAsync([.. paths.Values], cancellationToken))
            .ToDictionary(asset => asset.FullPath, StringComparer.Ordinal);
        var own = (await library.FindFilesOfAssetsAsync([.. known.Select(file => file.AssetId)], cancellationToken))
            .ToDictionary(asset => asset.AssetId);
        var ready = new List<ReadyFile>(known.Count);
        foreach (var file in known)
        {
            var path = paths[file.Id];
            var sight = reader.LookAtFile(path);

            // Every file was analysed when a scan found it. One that somehow was not is analysed here,
            // because an asset without streams cannot be planned for playback.
            var inspection = file.MediaInfoJson is null && sight.Status == LibraryFileStatus.Present
                ? await inspector.AnalyseAsync(path, file.Fingerprint, cancellationToken)
                : null;
            ready.Add(new ReadyFile(
                file, roots[file.RootId], units[file.Id], sight, inspection, held.GetValueOrDefault(path), own.GetValueOrDefault(file.AssetId)));
        }

        await unitOfWork.ExecuteAsync(
            async token =>
            {
                foreach (var file in ready)
                {
                    await RegisterAsync(file, linked.Work, token);
                }
            },
            cancellationToken);
        dbContext.ChangeTracker.Clear();
    }

    /// <param name="Held">What the library already has at this path, from an earlier time it was adopted.</param>
    /// <param name="Own">What the library has the file's own asset as.</param>
    private sealed record ReadyFile(
        LibraryFile Row,
        LibraryRoot Root,
        IReadOnlyList<Guid> Units,
        LibraryFileSight Sight,
        LibraryFileInspection? Inspection,
        TrackedMediaFile? Held,
        TrackedMediaFile? Own)
    {
        /// <summary>
        /// Whether the asset is of other episodes or another title than the file is now said to hold. It stays
        /// with them, and with whatever plays there since: a file never takes it along.
        /// </summary>
        public bool HasAnothersAsset(Guid workId) =>
            Own is not null && (Own.WorkId != workId || (Own.UnitIds.Count > 0 && !Own.UnitIds.ToHashSet().SetEquals(Units)));
    }

    private async Task RegisterAsync(ReadyFile ready, WorkSummary work, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var file = Track(ready.Row);
        var takesOver = file.TakesOver;
        file.LinkWork(work.Id.Value);
        if (ready.Inspection?.Media is { } media)
        {
            file.RecordMedia(media);
        }

        if (Refuse(file, ready, now))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        if (ready.HasAnothersAsset(work.Id.Value))
        {
            file.StartNewAsset();
        }

        var isBack = false;
        if (takesOver)
        {
            if (!await TakeOverAsync(file, ready.Units, cancellationToken))
            {
                file.MarkNeedsReview(
                    LibraryReasons.EpisodesOverlap, "The copy in use holds other episodes as well, and they would be left without a file.");
                await dbContext.SaveChangesAsync(cancellationToken);
                return;
            }

            isBack = file.AssetRevision > 0;
        }
        else if (await rivals.FindAsync(file, work.HasAsset, registeredOnly: true, cancellationToken) is { } rival)
        {
            if (rival.CoversEverything)
            {
                file.MarkDuplicate(rival.Kind, rival.File?.Id, LibraryReasons.ExtraCopy, rival.Detail);
            }
            else
            {
                file.MarkNeedsReview(LibraryReasons.EpisodesOverlap, $"It holds episodes the library has and others it does not. {rival.Detail}");
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }
        else if (await FindLostAsync(file, ready.Units, cancellationToken) is { } lost)
        {
            // The same film or episodes were here in a file that is gone: this one carries on in its place.
            file.TakeAssetFrom(lost);
            lost.ReturnAsCopy();
            isBack = true;
        }
        else if (ready.Held is { State: not MediaAssetState.Active, IsCurrent: true } before
            && before.WorkId == work.Id.Value
            && before.UnitIds.ToHashSet().SetEquals(ready.Units))
        {
            // This very file was in the library before, in a folder that was removed and added again.
            file.ContinueAsset(before.AssetId, before.FileRevision);
        }

        file.Register(work.Id.Value, ready.Units);
        await (isBack
            ? events.ReplacedAsync(ready.Root, file, cancellationToken)
            : events.AdoptedAsync(ready.Root, file, cancellationToken));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Whether the file is not what was accepted any more. A scan finds out what became of it.</summary>
    private static bool Refuse(LibraryFile file, ReadyFile ready, DateTimeOffset now)
    {
        switch (ready.Sight.Status)
        {
            case LibraryFileStatus.Gone:
                file.MarkMissing(now);
                return true;
            case LibraryFileStatus.Unknown:
                file.MarkFailed(LibraryReasons.NotReadable, "It could not be looked at when it was going to be added. The next scan tries again.");
                return true;
        }

        if (ready.Sight.Size != file.Size || ready.Sight.ModifiedAt != file.ModifiedAt)
        {
            file.MarkNeedsReview(LibraryReasons.FileChanged, "It changed after it was scanned. The next scan reads it again.");
            return true;
        }

        if (ready.Inspection is { Problem: { } problem } inspection)
        {
            file.MarkFailed(problem, inspection.Detail);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Puts the file in the place of whatever the library plays for its episodes. The asset itself is kept
    /// when both hold exactly the same, and with it everybody's place in it. False when the copy in use
    /// holds something this file does not.
    /// </summary>
    private async Task<bool> TakeOverAsync(LibraryFile file, IReadOnlyList<Guid> units, CancellationToken cancellationToken)
    {
        var mine = units.ToHashSet();
        var rows = await rivals.FilesLikeAsync(file, [LibraryFileState.Registered], cancellationToken);
        var tracked = rows.Select(row => row.AssetId).ToHashSet();
        var assets = (await rivals.AssetsOfAsync(file, units, cancellationToken))
            .Where(asset => !tracked.Contains(asset.AssetId))
            .ToList();
        if (rows.Any(row => !mine.IsSupersetOf(row.UnitIds)) || assets.Any(asset => !mine.IsSupersetOf(asset.UnitIds)))
        {
            return false;
        }

        foreach (var row in rows)
        {
            row.MarkDuplicate(LibraryRivals.KindOf(row, file), file.Id, LibraryReasons.Replaced, $"Replaced by {file.RelativePath}.");
        }

        // First, because one file at a time may be behind an asset.
        await dbContext.SaveChangesAsync(cancellationToken);
        if (rows.FirstOrDefault(row => mine.SetEquals(row.UnitIds)) is { } same)
        {
            file.TakeAssetFrom(same);
        }
        else if (assets.FirstOrDefault(asset => mine.SetEquals(asset.UnitIds)) is { } imported)
        {
            file.ContinueAsset(imported.AssetId, imported.FileRevision);
        }

        return true;
    }

    /// <summary>The missing file whose place this one can take.</summary>
    private async Task<LibraryFile?> FindLostAsync(LibraryFile file, IReadOnlyList<Guid> units, CancellationToken cancellationToken)
    {
        var mine = units.ToHashSet();
        return (await rivals.FilesLikeAsync(file, [LibraryFileState.Missing], cancellationToken))
            .FirstOrDefault(other => other.ReturnsTo == LibraryFileState.Registered && mine.SetEquals(other.UnitIds));
    }

    // -- series whose episodes are not there ------------------------------------------------------

    /// <summary>
    /// Files that name episodes the catalogue does not have. Either they are on their way, or the record
    /// is older than they are and is asked for again, or nobody knows them and a person has to say.
    /// </summary>
    private async Task SettleUnknownEpisodesAsync(List<LibraryFile> files, LinkedWork linked, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var link = linked.Link;
        if (link.Enrichment == LibraryEnrichment.Pending)
        {
            await WaitAsync(files, linked, now, cancellationToken);
            return;
        }

        var canAsk = link.Provider is not null && link.ExternalId is not null;
        if (link.Enrichment == LibraryEnrichment.GivenUp)
        {
            // Accepted again after the provider was given up on: somebody expects it to answer now.
            if (canAsk && files.Any(file => file.Attempts == 0))
            {
                await works.AskAgainAsync(link.Id, cancellationToken);
                await WaitAsync(files, linked, now, cancellationToken);
                return;
            }

            await SaveAsync(files, file => Review(file, LibraryReasons.StructureUnavailable, canAsk
                ? "The metadata provider did not give the episodes of the series. Adopt it again when it answers."
                : "Nobody can say which episodes the series has. Choose it from a metadata provider."), cancellationToken);
            return;
        }

        var snapshot = await metadata.GetLatestSnapshotForWorkAsync(link.WorkId, cancellationToken);
        var structure = snapshot is null ? null : await metadata.GetSeriesStructureAsync(snapshot.Id, cancellationToken);
        var onTheirWay = files.Where(file => structure is not null && Has(structure, file)).ToList();
        if (onTheirWay.Count > 0)
        {
            await SaveAsync(
                onTheirWay,
                file =>
                {
                    if (now - link.RefreshedAt > StructureTimeout)
                    {
                        Review(file, LibraryReasons.StructureUnavailable, "The provider gave the episodes and they never reached the catalogue.");
                        return;
                    }

                    file.LinkWork(linked.Work.Id.Value);
                    file.PostponeAdoption(
                        now + TimeSpan.FromSeconds(Math.Min(2 + file.Attempts, 30)),
                        LibraryReasons.WaitingForEpisodes,
                        "Waiting for the episodes of the series to be added.");
                },
                cancellationToken);
        }

        var unknown = files.Except(onTheirWay).ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        if (canAsk && now - link.RefreshedAt > RecordIsRecent)
        {
            await works.AskAgainAsync(link.Id, cancellationToken);
            await WaitAsync(unknown, linked, now, cancellationToken);
            return;
        }

        await SaveAsync(unknown, file => Review(file, LibraryReasons.EpisodeUnknown, structure is { Episodes.Count: > 0 }
            ? "The series has no such season or episode. Say which one it is."
            : "The metadata provider lists no episodes for this series."), cancellationToken);
    }

    private static void Review(LibraryFile file, string reason, string detail) => file.MarkNeedsReview(reason, detail);

    /// <summary>
    /// Leaves the files until the record of their series is there: linked to it, they are not picked up
    /// again before that.
    /// </summary>
    private Task WaitAsync(List<LibraryFile> files, LinkedWork linked, DateTimeOffset now, CancellationToken cancellationToken) =>
        SaveAsync(
            files,
            file =>
            {
                file.LinkWork(linked.Work.Id.Value);
                file.PostponeAdoption(
                    now, LibraryReasons.WaitingForEpisodes, "Waiting for the metadata provider to say which episodes the series has.");
            },
            cancellationToken);

    private static bool Has(MetadataSeriesStructure structure, LibraryFile file) =>
        file.EpisodeNumbers.Length > 0
            ? file.EpisodeNumbers.All(number => structure.Episodes.Any(episode => episode.SeasonNumber == file.SeasonNumber && episode.Number == number))
            : file.AbsoluteNumbers.Length > 0
                ? file.AbsoluteNumbers.All(number => structure.Episodes.Any(episode => episode.AbsoluteNumber == number))
                : structure.Episodes.Any(episode => episode.AirDate == file.AirDate);

    // -- saving -----------------------------------------------------------------------------------

    private async Task SaveAsync(List<LibraryFile> files, Action<LibraryFile> change, CancellationToken cancellationToken)
    {
        await unitOfWork.ExecuteAsync(
            async token =>
            {
                files.ForEach(file => change(Track(file)));
                await dbContext.SaveChangesAsync(token);
            },
            cancellationToken);
        dbContext.ChangeTracker.Clear();
    }

    private async Task PostponeAfterFaultAsync(List<Guid> ids, CancellationToken cancellationToken)
    {
        dbContext.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var files = await dbContext.LibraryFiles
            .Where(file => ids.Contains(file.Id) && file.State == LibraryFileState.Adopting)
            .ToListAsync(cancellationToken);
        foreach (var file in files)
        {
            if (file.Attempts >= MaxFaults)
            {
                file.MarkNeedsReview(LibraryReasons.AdoptionFailed, "Adding it to the library failed several times. The log says why.");
            }
            else
            {
                file.PostponeAdoption(
                    now + LibraryWork.DelayAfter(file.Attempts + 1), LibraryReasons.TryingAgain, "Adding it failed; it is tried again.");
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        dbContext.ChangeTracker.Clear();
    }

    /// <summary>The row, tracked with the version it was read with; see the scan's own use of it.</summary>
    private LibraryFile Track(LibraryFile file)
    {
        if (dbContext.LibraryFiles.Local.FindEntry(file.Id)?.Entity is not { } tracked)
        {
            return dbContext.LibraryFiles.Attach(file).Entity;
        }

        return tracked == file || tracked.Version == file.Version
            ? tracked
            : throw new DbUpdateConcurrencyException("A library file changed while it was being adopted.");
    }
}
