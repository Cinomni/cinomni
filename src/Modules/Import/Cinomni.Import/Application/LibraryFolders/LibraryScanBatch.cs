using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// One batch of a scan: compares a few dozen paths with what is on record, reads only the files that are
/// new or different, and saves the outcome with the point the scan reached.
/// </summary>
public sealed class LibraryScanBatch(
    ImportDbContext dbContext,
    IUnitOfWork unitOfWork,
    ILibraryFileReader reader,
    LibraryFileInspector inspector,
    LibraryFileOrigins origins,
    LibraryIdentification identification,
    LibraryFileEvents events,
    LibraryRivals rivals,
    ILibraryQuery library,
    LandedFiles landed,
    ImportOptions importOptions,
    LibraryFolderOptions options,
    TimeProvider clock)
{
    /// <summary>How long reading files may go on before the scan is asked whether it was cancelled.</summary>
    private static readonly TimeSpan CancellationCheck = TimeSpan.FromSeconds(1);

    /// <summary>False when the scan was cancelled, in which case nothing of the batch is saved.</summary>
    public async Task<bool> SaveAsync(
        Guid scanId,
        LibraryRoot root,
        LibraryMatchSession session,
        IReadOnlyList<LibraryEntry> entries,
        ScanTally counted,
        string? cursor,
        Func<CancellationToken, Task<bool>> isCancelled,
        CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            if (await isCancelled(cancellationToken))
            {
                return false;
            }

            var findings = await CompareAsync(root, entries, cancellationToken);
            if (!await ReadAsync(root, findings, isCancelled, cancellationToken))
            {
                return false;
            }

            await origins.DecideAsync(root, findings, cancellationToken);
            await identification.IdentifyAsync(root, session, findings, cancellationToken);
            try
            {
                await unitOfWork.ExecuteAsync(
                    async token =>
                    {
                        var tally = counted.Copy();
                        foreach (var finding in findings)
                        {
                            await ApplyAsync(root, session, finding, tally, token);
                        }

                        var scan = await dbContext.LibraryScans.FirstAsync(row => row.Id == scanId, token);
                        scan.Advance(tally, cursor);
                        await KeepSkippedAsync(scanId, tally, token);
                        if (findings.Any(finding => finding.Kind == FindingKind.Settling))
                        {
                            scan.Remark(
                                LibraryReasons.FilesSettling,
                                "Some files were being written or had just arrived. The next scan looks at them.");
                        }

                        await dbContext.SaveChangesAsync(token);
                    },
                    cancellationToken);
                dbContext.ChangeTracker.Clear();
                return true;
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // An administrator or the adoption worker changed one of these files meanwhile. The batch
                // is read again from the rows as they are now.
            }
        }
    }

    // -- comparing --------------------------------------------------------------------------------

    /// <summary>Says what each path is against the record: known, changed, moved, new, or another name of a file.</summary>
    private async Task<List<LibraryFinding>> CompareAsync(
        LibraryRoot root, IReadOnlyList<LibraryEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return [];
        }

        var keys = entries.Select(entry => LibraryFile.KeyOf(entry.RelativePath)).ToList();
        var known = (await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.RootId == root.Id && keys.Contains(file.PathKey))
                .ToListAsync(cancellationToken))
            .ToDictionary(file => file.PathKey);

        var paths = entries.Select(entry => root.FullPathOf(entry.RelativePath)).ToList();
        var held = (await library.FindFilesAsync(paths, cancellationToken)).ToDictionary(file => file.FullPath, StringComparer.Ordinal);
        var identities = entries.Where(entry => entry.Identity is not null).Select(entry => entry.Identity).ToList();
        var sameNumber = (await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.Identity != null && identities.Contains(file.Identity))
                .ToListAsync(cancellationToken))
            .ToLookup(file => file.Identity!);
        // Those of files that may have been renamed too: one the library has replaced meanwhile is not to be
        // played again because it has another name.
        var registered = known.Values
            .Concat(sameNumber.SelectMany(files => files).Where(file => file.RootId == root.Id))
            .Where(file => file.State == LibraryFileState.Registered)
            .Select(file => file.AssetId)
            .Distinct()
            .ToList();
        var assets = registered.Count == 0
            ? []
            : (await library.FindFilesOfAssetsAsync(registered, cancellationToken)).ToDictionary(asset => asset.AssetId);
        // A file Cinomni itself moved is known by its asset, wherever its row still says it is.
        var playing = held.Values.Where(IsPlaying).Select(asset => asset.AssetId).ToList();
        var ofAsset = playing.Count == 0
            ? []
            : (await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.RootId == root.Id && file.State == LibraryFileState.Registered && playing.Contains(file.AssetId))
                .ToListAsync(cancellationToken)).ToDictionary(file => file.AssetId);
        var landedAt = playing.Count == 0
            ? []
            : await dbContext.Matches.AsNoTracking()
                .Where(match => match.LandedAt != null && playing.Contains(match.AssetId))
                .GroupBy(match => match.AssetId)
                .ToDictionaryAsync(matches => matches.Key, matches => matches.Max(match => match.LandedAt), cancellationToken);
        var landing = root.Kind == LibraryRootKind.Managed
            ? (await dbContext.Jobs.AsNoTracking()
                .SelectMany(job => job.Matches)
                .Where(match => match.TargetPath != null && paths.Contains(match.TargetPath))
                .Select(match => match.TargetPath!)
                .ToListAsync(cancellationToken))
                .Concat((await landed.FindLandingsUnderWayAsync(paths, cancellationToken)).Select(landing => landing.Path))
                .ToHashSet(StringComparer.Ordinal)
            : [];

        var roots = await dbContext.LibraryRoots.AsNoTracking().ToDictionaryAsync(row => row.Id, cancellationToken);

        var now = clock.GetUtcNow();
        var firstOfNumber = new Dictionary<string, string>(StringComparer.Ordinal);
        var movedFrom = new HashSet<Guid>();
        var findings = new List<LibraryFinding>(entries.Count);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var row = known.GetValueOrDefault(keys[index]);
            var path = paths[index];
            var asset = held.GetValueOrDefault(path);

            if (entry.Kind != LibraryEntryKind.File)
            {
                findings.Add(Unreadable(entry, path, row));
                continue;
            }

            if (row is null && asset is not null && IsPlaying(asset)
                && ofAsset.GetValueOrDefault(asset.AssetId) is { } relocated && IsGone(root, relocated) && movedFrom.Add(relocated.Id))
            {
                row = relocated;
            }

            if (row is null && entry.Identity is { } number)
            {
                if (IsAnotherName(entry, number, firstOfNumber, sameNumber[number], roots))
                {
                    findings.Add(new LibraryFinding(entry, path, FindingKind.OtherName));
                    continue;
                }

                // The same file under another name, whose old name is gone: it was renamed or moved.
                row = sameNumber[number].FirstOrDefault(file => file.RootId == root.Id
                    && file.Size == entry.Size
                    && file.ModifiedAt == entry.ModifiedAt
                    && !movedFrom.Contains(file.Id)
                    && IsGone(root, file));
                if (row is not null)
                {
                    movedFrom.Add(row.Id);
                }
            }

            var isMoved = row is not null && row.PathKey != keys[index];
            var assetOfRow = row is null ? null : assets.GetValueOrDefault(row.AssetId);
            var kind = row is not null && asset is not null && IsAsLastSeen(row, entry)
                && HasNotHeard(asset, row, assetOfRow, ofAsset.GetValueOrDefault(asset.AssetId), landedAt.GetValueOrDefault(asset.AssetId))
                    ? FindingKind.Settling
                    : KindOf(root, entry, row, asset, landing.Contains(path), now);
            findings.Add(new LibraryFinding(entry, path, kind, row)
            {
                IsMoved = isMoved,
                Held = asset,
                Asset = assetOfRow,
                LeftBehindAt = isMoved || assetOfRow is null ? null : LeftBehindAt(row!, assetOfRow, path),
            });
        }

        return findings;
    }

    private FindingKind KindOf(
        LibraryRoot root, LibraryEntry entry, LibraryFile? row, TrackedMediaFile? held, bool isLanding, DateTimeOffset now)
    {
        // What the library plays from exactly this path is that asset's file, whoever put it there.
        if (held is not null && IsPlaying(held) && (row?.State != LibraryFileState.Registered || row.AssetId != held.AssetId))
        {
            return FindingKind.Recognised;
        }

        if (root.Kind == LibraryRootKind.Managed && row is null
            && ((isLanding && held is null) || now - Latest(entry) < options.SettleTime))
        {
            return FindingKind.Settling;
        }

        if (row is null)
        {
            return FindingKind.New;
        }

        if (row.State == LibraryFileState.Missing)
        {
            return FindingKind.Returned;
        }

        if (!IsAsLastSeen(row, entry) || LibraryReasons.NeedsProbe(row.Reason))
        {
            return FindingKind.Changed;
        }

        return LibraryReasons.IsTransient(row.Reason) ? FindingKind.Unidentified : FindingKind.Unchanged;
    }

    /// <summary>
    /// Whether the library plays something from here only because it has not heard yet what became of it: the
    /// file was given to another title, left out, or gave its place to another copy a moment ago. Believing the
    /// library would undo that, so nothing is said about the file until the next scan.
    /// </summary>
    /// <param name="held">What the library has at the path of the file.</param>
    /// <param name="row">The file.</param>
    /// <param name="asset">What the library makes of the row's own asset, if the row is registered.</param>
    /// <param name="holder">The registered file that is behind <paramref name="held"/>.</param>
    /// <param name="landedAt">When <paramref name="held"/> landed. After the file was last seen, it is an import nobody has met.</param>
    private static bool HasNotHeard(
        TrackedMediaFile held, LibraryFile row, TrackedMediaFile? asset, LibraryFile? holder, DateTimeOffset? landedAt)
    {
        var isRegistered = row.State == LibraryFileState.Registered;
        if (!IsPlaying(held) || (isRegistered && row.AssetId == held.AssetId))
        {
            return false;
        }

        if ((row.AssetId == held.AssetId ? row : holder) is { } behind)
        {
            return held.FileRevision < behind.AssetRevision;
        }

        if (row.State != LibraryFileState.Adopting && !row.MatchLocked)
        {
            return false;
        }

        return isRegistered ? asset is null || asset.FileRevision < row.AssetRevision : !(landedAt > row.LastSeenAt);
    }

    private static bool IsAsLastSeen(LibraryFile row, LibraryEntry entry) => row.Size == entry.Size && row.ModifiedAt == entry.ModifiedAt;

    private static bool IsPlaying(TrackedMediaFile held) => held is { State: MediaAssetState.Active, IsCurrent: true };

    private static DateTimeOffset Latest(LibraryEntry entry) =>
        entry.ChangedAt > entry.ModifiedAt ? entry.ChangedAt : entry.ModifiedAt;

    private static LibraryFinding Unreadable(LibraryEntry entry, string path, LibraryFile? row)
    {
        var (reason, detail) = entry.Kind switch
        {
            LibraryEntryKind.PathTooLong => (LibraryReasons.PathTooLong, "The path is too long to be stored or played."),
            LibraryEntryKind.UnreadableName => (LibraryReasons.UnreadableName, "The name holds bytes that are not text, so it cannot be opened. Rename it."),
            _ => (LibraryReasons.NotReadable, "It is there, but Cinomni may not read it. Check its permissions."),
        };
        return new LibraryFinding(entry, path, FindingKind.Unreadable, row)
        {
            Inspection = new LibraryFileInspection(null, null, Problem: reason, Detail: detail),
        };
    }

    /// <summary>
    /// Whether a new path is only a second name of a file already on record or already met. The other name
    /// is looked at now rather than believed: inode numbers are used again once a file is deleted.
    /// </summary>
    private bool IsAnotherName(
        LibraryEntry entry,
        string number,
        Dictionary<string, string> firstOfNumber,
        IEnumerable<LibraryFile> sameNumber,
        Dictionary<Guid, LibraryRoot> roots)
    {
        if (!firstOfNumber.TryAdd(number, entry.RelativePath))
        {
            return true;
        }

        return sameNumber.Any(file => roots.TryGetValue(file.RootId, out var root)
            && reader.LookAtFile(root.FullPathOf(file.RelativePath)) is { Status: LibraryFileStatus.Present } sight
            && sight.Identity == number);
    }

    /// <summary>
    /// Where the library still looks for a file it plays, when that is not <paramref name="path"/> and
    /// nothing is there. A folder that was copied, and not moved, still has its files in both places, and the
    /// library goes on playing the ones it knows until they are gone.
    /// </summary>
    private string? LeftBehindAt(LibraryFile row, TrackedMediaFile asset, string path) =>
        row.State == LibraryFileState.Registered && IsPlaying(asset) && asset.FileRevision >= row.AssetRevision
        && asset.FullPath != path && reader.LookAtFile(asset.FullPath).Status == LibraryFileStatus.Gone
            ? asset.FullPath
            : null;

    private bool IsGone(LibraryRoot root, LibraryFile file) =>
        reader.LookAtFile(root.FullPathOf(file.RelativePath)).Status == LibraryFileStatus.Gone;

    // -- reading ----------------------------------------------------------------------------------

    /// <summary>
    /// Reads the content of the files that need it, a few at a time. False when the scan was cancelled:
    /// a batch of files that each take a minute to analyse must not hold the answer back.
    /// </summary>
    private async Task<bool> ReadAsync(
        LibraryRoot root,
        List<LibraryFinding> findings,
        Func<CancellationToken, Task<bool>> isCancelled,
        CancellationToken cancellationToken)
    {
        foreach (var finding in findings.Where(finding => finding.Kind == FindingKind.New || (finding.IsMoved && finding.Row is not null)))
        {
            identification.ReadName(finding);
        }

        foreach (var finding in findings.Where(finding => finding.Kind == FindingKind.New))
        {
            if (finding.Entry.Size < importOptions.MinBytesFor(LibraryMatchSession.WorkKindOf(finding.Name!.Name.Kind)))
            {
                finding.Kind = FindingKind.Tiny;
            }
        }

        var pending = findings.Where(finding => finding.NeedsReading).ToList();
        var checkedAt = clock.GetTimestamp();
        foreach (var chunk in pending.Chunk(options.ParallelProbes))
        {
            await Task.WhenAll(chunk.Select(finding => InspectAsync(finding, cancellationToken)));
            if (clock.GetElapsedTime(checkedAt) > CancellationCheck)
            {
                if (await isCancelled(cancellationToken))
                {
                    return false;
                }

                checkedAt = clock.GetTimestamp();
            }
        }

        await FindMovedByContentAsync(root, findings, cancellationToken);
        await FindImportedBeforeTheMoveAsync(root, findings, cancellationToken);
        return true;
    }

    private async Task InspectAsync(LibraryFinding finding, CancellationToken cancellationToken)
    {
        // A recognised file was analysed when it was imported; its fingerprint is what a later move is
        // recognised by, and the only thing missing here.
        if (finding.Kind == FindingKind.Recognised)
        {
            var fingerprint = await reader.FingerprintAsync(finding.FullPath, cancellationToken);
            finding.Inspection = new LibraryFileInspection(fingerprint, null, IsSameContent: true);
            return;
        }

        var row = finding.Row;
        // One the library plays needs no analysis of its own to be known: Cinomni imported it, and only its
        // content says whether it is still that file. A copy of the library can have changed every date in it.
        var isKnown = row is not null && !LibraryReasons.NeedsProbe(row.Reason)
            && (row.MediaInfoJson is not null || row.State == LibraryFileState.Registered);
        finding.Inspection = await inspector.InspectAsync(finding.FullPath, isKnown ? row!.Fingerprint : null, cancellationToken);
    }

    /// <summary>
    /// A new path with the content of a file whose own path is gone is that file, moved across
    /// filesystems or restored from a copy.
    /// </summary>
    private async Task FindMovedByContentAsync(LibraryRoot root, List<LibraryFinding> findings, CancellationToken cancellationToken)
    {
        var fresh = findings.Where(finding => finding is { Kind: FindingKind.New, Inspection.Fingerprint: not null }).ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        var prints = fresh.Select(finding => finding.Inspection!.Fingerprint).ToList();
        var same = (await dbContext.LibraryFiles.AsNoTracking()
                .Where(file => file.RootId == root.Id && file.Fingerprint != null && prints.Contains(file.Fingerprint))
                .ToListAsync(cancellationToken))
            .ToLookup(file => file.Fingerprint!);
        var taken = findings.Where(finding => finding.Row is not null).Select(finding => finding.Row!.Id).ToHashSet();
        foreach (var finding in fresh)
        {
            var name = Path.GetFileName(finding.Entry.RelativePath);
            var row = same[finding.Inspection!.Fingerprint!]
                .Where(file => !taken.Contains(file.Id) && IsGone(root, file))
                .OrderByDescending(file => Path.GetFileName(file.RelativePath) == name)
                .ThenByDescending(file => file.State == LibraryFileState.Registered || file.ReturnsTo == LibraryFileState.Registered)
                .FirstOrDefault();
            if (row is null)
            {
                continue;
            }

            taken.Add(row.Id);
            finding.Row = row;
            finding.IsMoved = true;
            finding.Kind = row.State == LibraryFileState.Missing ? FindingKind.Returned : FindingKind.Unchanged;
        }
    }

    /// <summary>
    /// A new file of the library that an import put in the same place of the folder the library was in before,
    /// and that no scan had met there: it is that import's file, and not another copy of its title. One that
    /// the library does not play any more is known for what it was.
    /// </summary>
    private async Task FindImportedBeforeTheMoveAsync(LibraryRoot root, List<LibraryFinding> findings, CancellationToken cancellationToken)
    {
        var fresh = root.Kind != LibraryRootKind.Managed
            ? []
            : findings.Where(finding => finding is { Kind: FindingKind.New, Inspection.Fingerprint: not null }).ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        var prints = fresh.Select(finding => finding.Inspection!.Fingerprint).ToList();
        var imported = await dbContext.Matches.AsNoTracking()
            .Where(match => match.State == ImportFileMatchState.Registered && prints.Contains(match.Hash))
            .Select(match => new { match.AssetId, match.Hash })
            .ToListAsync(cancellationToken);
        var assets = imported.Count == 0
            ? []
            : (await library.FindFilesOfAssetsAsync([.. imported.Select(match => match.AssetId)], cancellationToken)).ToDictionary(asset => asset.AssetId);
        var byContent = imported.ToLookup(match => match.Hash!, match => assets.GetValueOrDefault(match.AssetId));
        foreach (var finding in fresh)
        {
            var place = finding.FullPath[root.Path.Length..];
            var asset = byContent[finding.Inspection!.Fingerprint!]
                .OfType<TrackedMediaFile>()
                .Where(asset => (IsPlaying(asset) || asset.State is MediaAssetState.Upgraded or MediaAssetState.Removed)
                    && asset.FullPath.EndsWith(place, StringComparison.Ordinal))
                .OrderByDescending(IsPlaying)
                .FirstOrDefault(asset => reader.LookAtFile(asset.FullPath).Status == LibraryFileStatus.Gone);
            if (asset is null)
            {
                continue;
            }

            finding.Held = asset;
            if (IsPlaying(asset))
            {
                finding.Kind = FindingKind.Recognised;
                finding.LeftBehindAt = asset.FullPath;
            }
        }
    }

    // -- saving -----------------------------------------------------------------------------------

    private async Task ApplyAsync(
        LibraryRoot root, LibraryMatchSession session, LibraryFinding finding, ScanTally tally, CancellationToken cancellationToken)
    {
        switch (finding.Kind)
        {
            case FindingKind.OtherName:
                tally.LeaveOut(LibrarySkipReason.OtherName, finding.Entry.RelativePath);
                return;
            case FindingKind.Tiny:
                tally.LeaveOut(LibrarySkipReason.TooSmall, finding.Entry.RelativePath);
                return;
            case FindingKind.Settling:
                tally.LeaveOut(LibrarySkipReason.Settling, finding.Entry.RelativePath);
                return;
        }

        tally.Seen++;
        var entry = finding.Entry;
        var now = clock.GetUtcNow();

        // Most files of most scans end here: seen, counted, and nothing written about them.
        if (!finding.IsMoved && finding.Row is not null && IsAsRecorded(finding))
        {
            tally.Unchanged++;
            Count(finding.Row, tally);
            return;
        }

        LibraryFile file;
        if (finding.Row is { } known)
        {
            file = Track(known);
        }
        else
        {
            file = LibraryFile.Create(root.Id, entry.RelativePath, LibraryFileState.NeedsReview, now);
            dbContext.LibraryFiles.Add(file);
            tally.New++;
        }

        if (finding.IsMoved)
        {
            file.MoveTo(entry.RelativePath);
            tally.Moved++;
        }

        if (finding.Origin is { } origin && origin != file.Origin)
        {
            file.RecordOrigin(origin);
        }

        switch (finding.Kind)
        {
            case FindingKind.Unreadable:
                SetUnreadable(file, finding);
                break;
            case FindingKind.Recognised:
                await RecogniseAsync(session, file, finding, now, cancellationToken);
                await ReportRecognisedAsync(root, file, finding, cancellationToken);
                break;
            case FindingKind.LetGo:
                Observe(file, finding, now);
                identification.Describe(file, finding);
                LibraryFileOrigins.LetGo(file, finding.Held!, finding.HeldWork);
                break;
            case FindingKind.New:
                Observe(file, finding, now);
                await identification.SettleAsync(session, file, finding, cancellationToken);
                break;
            case FindingKind.Unidentified:
                await identification.SettleAsync(session, file, finding, cancellationToken);
                break;
            case FindingKind.Changed:
                tally.Changed++;
                await ApplyChangeAsync(root, session, file, finding, now, cancellationToken);
                break;
            case FindingKind.Returned:
                await ApplyReturnAsync(root, session, file, finding, now, cancellationToken);
                break;
            case FindingKind.Unchanged:
                tally.Unchanged += finding.IsMoved ? 0 : 1;
                await ApplyUnchangedAsync(root, session, file, finding, now, cancellationToken);
                break;
        }

        // Saved one by one, inside the batch's transaction, so that the next file of the same title
        // finds this one.
        await dbContext.SaveChangesAsync(cancellationToken);
        Count(file, tally);
    }

    /// <summary>
    /// The row, tracked with the version it had when the batch was read, so that a change made since then
    /// is a conflict and not something this overwrites. Looking for copies may have loaded it already.
    /// </summary>
    private LibraryFile Track(LibraryFile known)
    {
        if (dbContext.LibraryFiles.Local.FindEntry(known.Id)?.Entity is not { } tracked)
        {
            return dbContext.LibraryFiles.Attach(known).Entity;
        }

        return tracked.Version == known.Version
            ? tracked
            : throw new DbUpdateConcurrencyException("A library file changed while the scan was reading it.");
    }

    /// <summary>
    /// Adds what the batch left out to what the scan already kept. In the batch's own transaction, with the
    /// point the scan reached, so a scan that is picked up again counts nothing twice.
    /// </summary>
    private async Task KeepSkippedAsync(Guid scanId, ScanTally tally, CancellationToken cancellationToken)
    {
        if (tally.LeftOut.Count == 0)
        {
            return;
        }

        var kept = await dbContext.LibraryScanSkips.Where(skip => skip.ScanId == scanId)
            .ToDictionaryAsync(skip => skip.Reason, cancellationToken);
        foreach (var (reason, names) in tally.LeftOut)
        {
            if (!kept.TryGetValue(reason, out var skip))
            {
                skip = dbContext.LibraryScanSkips.Add(new LibraryScanSkip { ScanId = scanId, Reason = reason }).Entity;
            }

            skip.Add(names);
        }
    }

    private static void Count(LibraryFile file, ScanTally tally)
    {
        switch (file.State)
        {
            case LibraryFileState.Matched:
                tally.Matched++;
                break;
            case LibraryFileState.NeedsReview:
                tally.NeedsReview++;
                break;
            case LibraryFileState.Duplicate:
                tally.Duplicates++;
                break;
            case LibraryFileState.Failed:
                tally.Failed++;
                break;
        }
    }

    /// <summary>
    /// Whether there is nothing to write about a file. One that has not changed may still need it: the
    /// filesystem was mounted again under other numbers, or the library no longer has the file the way its
    /// row says. One that cannot be read is as recorded when it could not be read before either.
    /// </summary>
    private static bool IsAsRecorded(LibraryFinding finding)
    {
        var file = finding.Row!;
        return finding.Kind switch
        {
            FindingKind.Unchanged => file.Identity == finding.Entry.Identity
                && !DependsOnAnotherFile(file)
                && (file.State != LibraryFileState.Registered || finding.Standing == AssetStanding.InUse),
            FindingKind.Unreadable => file.State == LibraryFileState.Ignored || file.Reason == finding.Inspection!.Problem,
            _ => false,
        };
    }

    /// <summary>
    /// Whether what this file is depends on another one still being there. That one may be gone by now,
    /// and then this is the only copy.
    /// </summary>
    private static bool DependsOnAnotherFile(LibraryFile file) =>
        file.State == LibraryFileState.Duplicate
        || file is { State: LibraryFileState.NeedsReview, Reason: LibraryReasons.EpisodesOverlap };

    private async Task ApplyUnchangedAsync(
        LibraryRoot root, LibraryMatchSession session, LibraryFile file, LibraryFinding finding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (file.Identity != finding.Entry.Identity)
        {
            file.Renumber(finding.Entry.Identity);
        }

        switch (file.State)
        {
            case LibraryFileState.Registered when LibraryFileOrigins.LetGo(file, finding.Standing):
                break;
            case LibraryFileState.Registered:
                switch (finding.Standing)
                {
                    case AssetStanding.BelievedMissing:
                        await events.ReplacedAsync(root, file, cancellationToken);
                        break;
                    case AssetStanding.LeftBehind:
                        await events.RelocatedAsync(root, file, finding.LeftBehindAt!, cancellationToken);
                        break;
                    default:
                        if (finding.IsMoved)
                        {
                            await events.ReplacedAsync(root, file, cancellationToken);
                        }

                        break;
                }

                break;
            case LibraryFileState.Matched or LibraryFileState.NeedsReview or LibraryFileState.Duplicate
                when finding.IsMoved || DependsOnAnotherFile(file):
                await identification.SettleAsync(session, file, finding, cancellationToken);
                break;
        }
    }

    private async Task ApplyChangeAsync(
        LibraryRoot root, LibraryMatchSession session, LibraryFile file, LibraryFinding finding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var inspection = finding.Inspection!;
        var wasUnreadable = LibraryReasons.NeedsProbe(file.Reason) || file.State == LibraryFileState.Failed;
        Observe(file, finding, now);
        if (inspection.Problem is not null)
        {
            SetUnreadable(file, finding);
            return;
        }

        switch (file.State)
        {
            case LibraryFileState.Registered when LibraryFileOrigins.LetGo(file, finding.Standing):
                break;
            case LibraryFileState.Registered when !inspection.IsSameContent:
                file.Register(file.WorkId!.Value, file.UnitIds);
                await events.ReplacedAsync(root, file, cancellationToken);
                break;
            case LibraryFileState.Registered when finding.LeftBehindAt is { } before:
                // Copying it to its new place changed its date and nothing else.
                await events.RelocatedAsync(root, file, before, cancellationToken);
                break;
            case LibraryFileState.Failed or LibraryFileState.Duplicate:
                await identification.SettleAsync(session, file, finding, cancellationToken);
                break;
            case LibraryFileState.NeedsReview when wasUnreadable || LibraryReasons.IsTransient(file.Reason):
                await identification.SettleAsync(session, file, finding, cancellationToken);
                break;
        }
    }

    private async Task ApplyReturnAsync(
        LibraryRoot root, LibraryMatchSession session, LibraryFile file, LibraryFinding finding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var before = file.EndAbsence();
        Observe(file, finding, now);
        if (finding.Inspection!.Problem is not null)
        {
            SetUnreadable(file, finding);
            return;
        }

        switch (before)
        {
            case LibraryFileState.Ignored:
                file.MarkIgnored(LibraryReasons.LeftOut, null);
                return;
            case LibraryFileState.Registered when file.WorkId is { } workId
                && await rivals.FindAsync(file, session.FindWork(workId)?.HasAsset ?? false, cancellationToken: cancellationToken) is null:
                // Back with the same identity, and with it everybody's place in it.
                file.Register(workId, file.UnitIds);
                await events.ReplacedAsync(root, file, cancellationToken);
                return;
            default:
                await identification.SettleAsync(session, file, finding, cancellationToken);
                return;
        }
    }

    private static void Observe(LibraryFile file, LibraryFinding finding, DateTimeOffset now)
    {
        var entry = finding.Entry;
        file.Observe(entry.Size, entry.ModifiedAt, finding.Inspection?.Fingerprint, entry.Identity, now);
        if (finding.Inspection?.Media is { } media)
        {
            file.RecordMedia(media);
        }
    }

    private async Task RecogniseAsync(
        LibraryMatchSession session, LibraryFile file, LibraryFinding finding, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Observe(file, finding, now);
        identification.Describe(file, finding);
        var held = finding.Held!;
        if (await dbContext.LibraryFiles.FirstOrDefaultAsync(
                other => other.AssetId == held.AssetId && other.State == LibraryFileState.Registered && other.Id != file.Id, cancellationToken)
            is { } before)
        {
            // The library plays the asset from here now. The file it played before is still there, as an
            // extra copy, and one file at a time may be behind an asset.
            before.MarkDuplicate(LibraryDuplicateKind.OtherQuality, file.Id, LibraryReasons.Replaced, $"Replaced by {file.RelativePath}.");
            file.TakeAssetFrom(before);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var target = session.FindWork(held.WorkId) is { } work ? LibraryMatchSession.TargetOf(work) : null;
        file.Recognise(
            held.AssetId,
            held.FileRevision,
            held.WorkId,
            held.UnitIds,
            finding.Origin ?? (held.Origin == MediaFileOrigin.Adopted ? LibraryFileOrigin.Adopted : LibraryFileOrigin.Imported),
            target);
    }

    /// <summary>Tells the library what it has wrong about a file it plays: where it is, or that it is another one.</summary>
    private async Task ReportRecognisedAsync(
        LibraryRoot root, LibraryFile file, LibraryFinding finding, CancellationToken cancellationToken)
    {
        if (finding.LeftBehindAt is { } before)
        {
            await events.RelocatedAsync(root, file, before, cancellationToken);
        }
        else if (finding.Origin == LibraryFileOrigin.Adopted && finding.Inspection!.Problem is not null)
        {
            SetUnreadable(file, finding);
        }
        else if (finding.Origin == LibraryFileOrigin.Adopted)
        {
            await events.ReplacedAsync(root, file, cancellationToken);
        }
    }

    private static void SetUnreadable(LibraryFile file, LibraryFinding finding)
    {
        var inspection = finding.Inspection!;
        if (file.State == LibraryFileState.Registered)
        {
            file.FlagUnreadable(inspection.Problem!, inspection.Detail);
        }
        else if (file.State != LibraryFileState.Ignored)
        {
            file.MarkFailed(inspection.Problem!, inspection.Detail);
        }
    }
}
