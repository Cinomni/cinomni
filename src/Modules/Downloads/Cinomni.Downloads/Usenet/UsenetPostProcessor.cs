using System.Globalization;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// Finishes a Usenet download once its articles are on disk: assembles the files, verifies them with
/// par2, repairs what the server did not have, and unpacks the archives into the video Import takes.
/// Each step is one persisted phase on the task, so a restart resumes the step that was running and
/// runs it again from its start; every step is written to be run again.
/// <para>
/// One step of one download runs at a time (the worker calls this in a loop), and never inside the
/// command queue: a repair or an extraction can take an hour, and the queue serves every module.
/// </para>
/// </summary>
public sealed class UsenetPostProcessor(
    DownloadsDbContext dbContext,
    UsenetTaskStore store,
    IUsenetTools tools,
    UsenetOptions options,
    UsenetStepGate gate,
    ILogger<UsenetPostProcessor> logger)
{
    /// <summary>Below this much free space an extraction is stopped, whatever its bound said when it began.</summary>
    public const long FreeFloor = 256L * 1024 * 1024;

    public const string ParityMissing =
        "The release's par2 file did not arrive whole, so the release could not be verified or repaired.";

    public const string ParityUnreadable =
        "par2 could not read this release's recovery data, so the release was not verified.";

    public const string ParityEscapes =
        "The release's par2 data names a file outside its own folder, so it was not repaired.";

    public const string RepairFailed = "par2 could not repair this release.";

    public const string ExtractFailed =
        "The archive could not be unpacked (it may be damaged, or protected by a password).";

    public const string ArchiveMissing = "The release's archive did not arrive whole, so it could not be unpacked.";

    public const string PieceMissing = "A piece of the video is missing, so it could not be joined.";

    public const string DiskFailed = "The download could not be finished on disk (it may be full).";

    public const string Unfinishable = "The download could not be finished.";

    public const string DiskRanLow = "The disk ran low on space while the archive was unpacked, so it was stopped.";

    public const string HolesWithoutPar2 =
        "Part of this release never arrived, and par2 is not available on this server to rebuild it.";

    public const string HolesOutsideParity =
        "Part of this release never arrived in a file its par2 data does not cover, so it cannot be rebuilt.";

    /// <summary>Finishes the next step of the oldest download waiting for one. False when none is waiting.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var next = await dbContext.Tasks
            .AsNoTracking()
            .Where(t => t.Protocol == UsenetDownloadService.Protocol
                && t.State == DownloadState.Downloading
                && (t.UsenetPhase == UsenetPhase.Verifying || t.UsenetPhase == UsenetPhase.Repairing || t.UsenetPhase == UsenetPhase.Unpacking))
            .OrderBy(t => t.CreatedAt)
            .Select(t => new { t.Id, t.SavePath, t.UsenetPhase })
            .FirstOrDefaultAsync(cancellationToken);
        if (next is null)
        {
            return false;
        }

        // Held by a pause or a removal, or another step already running: not now.
        using var step = gate.TryBegin(next.Id, cancellationToken);
        if (step is null)
        {
            return false;
        }

        var phase = next.UsenetPhase!.Value;
        Outcome outcome;
        try
        {
            outcome = await DecideAsync(next.SavePath, phase, step.Token);
        }
        catch (OperationCanceledException) when (step.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // A pause or a removal stopped the step; the program's process tree is already gone. The
            // release's files go back where the next step expects them before the hold is let go.
            Tidy(next.SavePath);
            logger.LogInformation("A Usenet download was paused or removed while it was being finished; the step was stopped.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A Usenet download could not be finished on disk.");
            outcome = Outcome.Fail(DiskFailed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Failing it frees the acquisition to look for another release. Trying the same step again on
            // every pass would hold up every download behind it.
            logger.LogError(ex, "A Usenet download could not be finished.");
            outcome = Outcome.Fail(Unfinishable);
        }

        try
        {
            await ApplyAsync(next.Id, next.SavePath, phase, outcome, step.Token);
        }
        catch (OperationCanceledException) when (step.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Tidy(next.SavePath);
        }

        return true;
    }

    /// <summary>What a step came to. Decided with no row in hand; applied to the row read afresh afterwards.</summary>
    private sealed record Outcome(
        string? Failure,
        UsenetPhase? NextPhase,
        string? Trigger,
        string? Note,
        IReadOnlyList<(string RelativePath, long Size)>? Videos)
    {
        public static Outcome Fail(string reason) => new(reason, null, null, null, null);

        public static Outcome MoveTo(UsenetPhase phase, string trigger, string note) => new(null, phase, trigger, note, null);

        public static Outcome Complete(IReadOnlyList<(string, long)> videos, string? trigger, string? note) => new(null, null, trigger, note, videos);
    }

    private async Task<Outcome> DecideAsync(string savePath, UsenetPhase phase, CancellationToken cancellationToken)
    {
        // A repair stopped part-way left the release's files in its own folder: they come back first.
        RestoreFromRepairFolder(savePath);

        // Settled once already, and stopped before the row said so: finish what was decided.
        if (ReadKept(savePath) is { } kept)
        {
            return Outcome.Complete(kept, null, null);
        }

        var nzb = Path.Combine(savePath, UsenetWorkspace.NzbFile);
        if (!File.Exists(nzb))
        {
            return Outcome.Fail("The NZB could not be read.");
        }

        var release = UsenetRelease.From(NzbDocumentParser.Parse(await File.ReadAllTextAsync(nzb, cancellationToken)));
        var available = await tools.DetectAsync(cancellationToken);
        var (_, chosen) = UsenetWorkspace.ReadRecovery(savePath);
        foreach (var file in release.FetchSet(available, chosen))
        {
            await UsenetWorkspace.AssembleAsync(savePath, file, cancellationToken);
        }

        return phase switch
        {
            UsenetPhase.Verifying => await VerifyAsync(savePath, release, available, cancellationToken),
            UsenetPhase.Repairing => await RepairAsync(savePath, release, available, cancellationToken),
            _ => await UnpackAsync(savePath, release, available, cancellationToken),
        };
    }

    private async Task<Outcome> VerifyAsync(string savePath, UsenetRelease release, UsenetToolAvailability available, CancellationToken cancellationToken)
    {
        var holed = HoledFiles(savePath, release, available);
        if (!release.CanRepair(available))
        {
            // par2 went missing since the articles were fetched (or could not be asked): a release with
            // holes cannot be finished without it, one without can be, unverified.
            return holed.Count > 0
                ? Outcome.Fail(HolesWithoutPar2)
                : AfterParity(savePath, release, "Verify", $"'{options.Par2Path}' is not installed, so the release was not verified.");
        }

        var main = Path.Combine(savePath, release.Index!.Name);
        if (!File.Exists(main))
        {
            return Outcome.Fail(ParityMissing);
        }

        var data = DataFiles(savePath);
        var report = Par2Report.FromVerify(await tools.VerifyAsync(savePath, main, data, UsenetWorkspace.ContentBytes(savePath, data), cancellationToken));

        // par2 vouches only for the files its set describes. A hole in any other file is one nothing
        // rebuilds, whatever par2 says about the rest.
        if (report.Verdict != ParityVerdict.Unusable && holed.Any(name => !report.Targets.Contains(name)))
        {
            return Outcome.Fail(HolesOutsideParity);
        }

        switch (report.Verdict)
        {
            case ParityVerdict.Intact:
                return AfterParity(savePath, release, "Verify", "par2 found every block of the release.");
            case ParityVerdict.Repairable:
                return Outcome.MoveTo(UsenetPhase.Repairing, "Repair", Plural(report.DamagedFiles + report.MissingFiles, "file is", "files are") + " damaged or missing; the recovery data on hand rebuilds them.");
            case ParityVerdict.NeedsMoreBlocks:
                return ChooseRecovery(savePath, release, report.NeededBlocks!.Value);
            default:
                return Outcome.Fail(ParityUnreadable);
        }
    }

    /// <summary>
    /// Fetches only as much recovery data as the verification said is short. A release that cannot carry
    /// enough fails now, with the numbers, rather than after fetching all of it.
    /// </summary>
    private static Outcome ChooseRecovery(string savePath, UsenetRelease release, int needed)
    {
        var (damaged, chosen) = UsenetWorkspace.ReadRecovery(savePath);
        var firstMeasure = damaged ?? needed;

        // Chosen before a stop, and never fetched: fetch those first rather than choose past them.
        var settled = UsenetWorkspace.ReadLines(savePath, UsenetWorkspace.ProgressFile);
        settled.UnionWith(UsenetWorkspace.ReadLines(savePath, UsenetWorkspace.MissingFile));
        var unfetched = release.Recovery
            .Where(volume => chosen.Contains(volume.Name) && !volume.Segments.All(segment => settled.Contains(segment.MessageId)))
            .ToList();
        if (unfetched.Count > 0)
        {
            return Outcome.MoveTo(
                UsenetPhase.Fetching,
                "FetchRecovery",
                $"par2 needs {Plural(needed, "more block", "more blocks")}; fetching the {Plural(unfetched.Count, "recovery file", "recovery files")} already chosen.");
        }

        var next = release.ChooseRecovery(needed, chosen);
        var nextKnown = next.Sum(volume => NzbPolicy.RecoveryBlocks(volume.Name) ?? 0);
        var nextUnknown = next.Any(volume => NzbPolicy.RecoveryBlocks(volume.Name) is null);
        if (next.Count == 0 || (!nextUnknown && nextKnown < needed))
        {
            return Outcome.Fail(Unrepairable(needed, release, chosen));
        }

        UsenetWorkspace.WriteRecovery(savePath, firstMeasure, chosen.Concat(next.Select(volume => volume.Name)));
        var holding = nextUnknown ? "recovery blocks" : Plural(nextKnown, "recovery block", "recovery blocks");
        return Outcome.MoveTo(
            UsenetPhase.Fetching,
            "FetchRecovery",
            $"par2 needs {Plural(needed, "more block", "more blocks")}; fetching {Plural(next.Count, "recovery file", "recovery files")} holding {holding}.");
    }

    /// <summary>
    /// Why par2 cannot repair the release, with two numbers measured against each other: what par2 still
    /// needs, and what is left to give it. Before any recovery is fetched that is all the release
    /// carries; after, it is what the recovery files not yet fetched hold.
    /// </summary>
    internal static string Unrepairable(int needed, UsenetRelease release, IReadOnlySet<string> fetched)
    {
        if (fetched.Count == 0)
        {
            return $"{Plural(needed, "block", "blocks")} of this release are missing or damaged, and it carries {Blocks(release.Recovery)} recovery blocks, so par2 cannot repair it.";
        }

        var left = release.Recovery.Where(volume => !fetched.Contains(volume.Name)).ToList();
        var after = Plural(fetched.Count, "recovery file", "recovery files");
        return left.Count == 0
            ? $"After {after}, par2 still needs {Plural(needed, "more block", "more blocks")}, and the release carries no more recovery data, so par2 cannot repair it."
            : $"After {after}, par2 still needs {Plural(needed, "more block", "more blocks")}, and the recovery files left hold {Blocks(left)}, so par2 cannot repair it.";
    }

    private static string Blocks(IReadOnlyCollection<NzbFile> volumes)
    {
        var known = volumes.Sum(volume => NzbPolicy.RecoveryBlocks(volume.Name) ?? 0).ToString(CultureInfo.InvariantCulture);
        return volumes.Any(volume => NzbPolicy.RecoveryBlocks(volume.Name) is null) ? "at least " + known : known;
    }

    /// <summary>The names of the fetched files an article of which the server did not have.</summary>
    private static HashSet<string> HoledFiles(string savePath, UsenetRelease release, UsenetToolAvailability available)
    {
        var missing = UsenetWorkspace.ReadLines(savePath, UsenetWorkspace.MissingFile);
        var (_, chosen) = UsenetWorkspace.ReadRecovery(savePath);
        return release.FetchSet(available, chosen)
            .Where(file => file.Segments.Any(segment => missing.Contains(segment.MessageId)))
            .Select(file => file.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task<Outcome> RepairAsync(string savePath, UsenetRelease release, UsenetToolAvailability available, CancellationToken cancellationToken)
    {
        if (!release.CanRepair(available))
        {
            return Outcome.Fail($"'{options.Par2Path}' is not installed, so the release could not be repaired.");
        }

        if (!File.Exists(Path.Combine(savePath, release.Index!.Name)))
        {
            return Outcome.Fail(ParityMissing);
        }

        // A repair writes every file the set names, so it runs in a folder that holds the release's files
        // and nothing else: the NZB and this module's working files are out of its reach whatever the set
        // says. The names are read from the set itself first, and the files come back afterwards.
        var room = Path.Combine(savePath, UsenetWorkspace.RepairFolder);
        Directory.CreateDirectory(room);
        ParityReport report;
        try
        {
            foreach (var path in DataFiles(savePath).Concat(ParityFiles(savePath)))
            {
                File.Move(path, Path.Combine(room, Path.GetFileName(path)));
            }

            if (await ParityNames.FirstUnsafeNameAsync(ParityFiles(room), cancellationToken) is not null)
            {
                return Outcome.Fail(ParityEscapes);
            }

            var data = DataFiles(room);
            var run = await tools.RepairAsync(room, Path.Combine(room, release.Index.Name), data, UsenetWorkspace.ContentBytes(room, data), cancellationToken);
            if (!Par2Report.NamesOnlyPlainFiles(run.Output))
            {
                return Outcome.Fail(ParityEscapes);
            }

            report = Par2Report.FromRepair(run);
        }
        finally
        {
            RestoreFromRepairFolder(savePath);
        }

        if (report.Verdict != ParityVerdict.Repaired)
        {
            return Outcome.Fail(report.Verdict == ParityVerdict.NeedsMoreBlocks
                ? Unrepairable(report.NeededBlocks!.Value, release, UsenetWorkspace.ReadRecovery(savePath).Volumes)
                : RepairFailed);
        }

        var (damaged, chosen) = UsenetWorkspace.ReadRecovery(savePath);
        var note = damaged is { } blocks
            ? $"par2 rebuilt {Plural(blocks, "block", "blocks")} using {Plural(chosen.Count, "recovery file", "recovery files")}."
            : "par2 repaired the release with the recovery data it carried.";
        return AfterParity(savePath, release, "Repaired", note);
    }

    /// <summary>After a verification or a repair: unpack if there is anything to unpack, else the release is done.</summary>
    private static Outcome AfterParity(string savePath, UsenetRelease release, string trigger, string note)
    {
        if (release.HasArchives || release.HasSplitVideo)
        {
            return Outcome.MoveTo(UsenetPhase.Unpacking, trigger == "Verify" ? "Verified" : trigger, note);
        }

        var videos = release.Files
            .Where(f => f.Role == NzbFileRole.Video)
            .Select(f => new FileInfo(Path.Combine(savePath, f.File.Name)))
            .Where(info => info.Exists)
            .Select(info => (info.Name, info.Length))
            .ToList();
        return videos.Count == 0
            ? Outcome.Fail(NzbPolicy.NoVideo)
            : Outcome.Complete(videos, trigger == "Verify" ? "Verified" : trigger, note);
    }

    private async Task<Outcome> UnpackAsync(string savePath, UsenetRelease release, UsenetToolAvailability available, CancellationToken cancellationToken)
    {
        // Whatever an interrupted extraction left is not trusted: the step starts again from the archives.
        var root = Path.GetFullPath(Path.Combine(savePath, UsenetWorkspace.UnpackFolder));
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        var kept = new List<(string RelativePath, long Size)>();
        foreach (var video in release.Files.Where(f => f.Role == NzbFileRole.Video))
        {
            var info = new FileInfo(Path.Combine(savePath, video.File.Name));
            if (info.Exists)
            {
                kept.Add((info.Name, info.Length));
            }
        }

        foreach (var group in release.Files.Where(f => f.Role == NzbFileRole.SplitVideo).GroupBy(f => Path.GetFileNameWithoutExtension(f.File.Name), StringComparer.Ordinal))
        {
            if (await JoinAsync(savePath, group.Key, group.Select(f => f.File.Name).ToList(), cancellationToken) is not { } joined)
            {
                return Outcome.Fail(PieceMissing);
            }

            kept.Add(joined);
        }

        var archives = release.Files.Where(f => f.Role == NzbFileRole.Archive).Select(f => f.File.Name).ToList();
        if (archives.Count == 0)
        {
            return kept.Count == 0 ? Outcome.Fail(NzbPolicy.NoVideo) : Outcome.Complete(kept, "Unpacked", JoinedNote(kept.Count));
        }

        if (!available.CanUnpack)
        {
            return Outcome.Fail(NzbPolicy.MissingUnpacker(options, available));
        }

        var first = NzbPolicy.FirstVolumes(archives.Where(name => File.Exists(Path.Combine(savePath, name)))).ToList();
        if (first.Count == 0)
        {
            return Outcome.Fail(ArchiveMissing);
        }

        var packed = UsenetWorkspace.ContentBytes(savePath, archives);
        var bound = UnpackBound.For(packed, UsenetWorkspace.FreeBytes(savePath));
        long listed = 0;
        Directory.CreateDirectory(root);
        for (var index = 0; index < first.Count; index++)
        {
            var archive = Path.GetFullPath(Path.Combine(savePath, first[index]));
            var listing = await tools.ListAsync(archive, cancellationToken);
            if (listing.OutputTruncated)
            {
                return Outcome.Fail(ArchiveListing.TooManyEntries);
            }

            if (!listing.Succeeded)
            {
                return Outcome.Fail(ArchiveListing.Unreadable);
            }

            var remaining = bound with { Bytes = Math.Max(0, bound.Bytes - listed) };
            var verdict = ArchiveListing.Judge(listing.Output, remaining);
            if (!verdict.Accepted)
            {
                return Outcome.Fail(verdict.Refusal!);
            }

            listed += verdict.UnpackedBytes;
            var output = Path.Combine(root, index.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(output);
            // Asked twice a second: past the bound, or with the disk nearly full whatever the bound said
            // when it was set, the program is stopped.
            var run = await tools.ExtractAsync(
                archive,
                output,
                packed,
                () => FolderBytes(root) > bound.Bytes || UsenetWorkspace.FreeBytes(savePath) < FreeFloor,
                cancellationToken);
            if (run.Stopped)
            {
                var written = FolderBytes(root);
                return Outcome.Fail(written > bound.Bytes ? ArchiveListing.TooLarge(written, bound) : DiskRanLow);
            }

            if (!run.Succeeded)
            {
                return Outcome.Fail(ExtractFailed);
            }
        }

        // The listing said what the archive holds; the disk says what the program wrote. Only the latter
        // is moved anywhere, and only after it has been checked the same way.
        var inspection = Inspect(root, bound);
        if (inspection.Refusal is { } refusal)
        {
            return Outcome.Fail(refusal);
        }

        var unpacked = 0;
        long unpackedBytes = 0;
        foreach (var (source, relative, size) in inspection.Videos)
        {
            var target = Path.GetFullPath(Path.Combine(savePath, relative));
            if (!target.StartsWith(Path.GetFullPath(savePath) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return Outcome.Fail(ArchiveListing.Escapes);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target, overwrite: true);
            kept.RemoveAll(video => video.RelativePath == relative);
            kept.Add((relative, size));
            unpacked++;
            unpackedBytes += size;
        }

        if (kept.Count == 0)
        {
            return Outcome.Fail(ArchiveListing.NoVideo);
        }

        return Outcome.Complete(
            kept,
            "Unpacked",
            $"Unpacked {Plural(unpacked, "video file", "video files")} ({ArchiveListing.Size(unpackedBytes)}) from {Plural(first.Count, "archive", "archives")}.");
    }

    private sealed record Inspection(string? Refusal, IReadOnlyList<(string Source, string Relative, long Size)> Videos);

    /// <summary>
    /// Walks what the extraction wrote, without following anything: a link or a reparse point anywhere
    /// refuses the lot, as does a path that resolves outside the folder or a total over the bound. The
    /// videos are kept unless they sit under a hidden name.
    /// </summary>
    private static Inspection Inspect(string root, UnpackBound bound)
    {
        var videos = new List<(string, string, long)>();
        long total = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        var prefix = root + Path.DirectorySeparatorChar;
        while (pending.Count > 0)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return new Inspection(ArchiveListing.HoldsLink, []);
                }

                var full = Path.GetFullPath(entry.FullName);
                if (!full.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return new Inspection(ArchiveListing.Escapes, []);
                }

                if (entry is DirectoryInfo directory)
                {
                    pending.Push(directory);
                    continue;
                }

                // .NET lists a device or a pipe as a file and does not say which: the listing, which names
                // the type of every entry, is what keeps those out. Here one would be a file of no length
                // and, unless named like a video, deleted with everything else that is not kept.
                var file = (FileInfo)entry;

                total += file.Length;
                if (total > bound.Bytes)
                {
                    return new Inspection(ArchiveListing.TooLarge(total, bound), []);
                }

                // The first segment is the folder of the archive it came from; the rest is the archive's own path.
                var inArchive = Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar).Skip(1).ToArray();
                if (NzbPolicy.IsVideo(file.Name) && inArchive.Length > 0 && !inArchive.Any(segment => segment.StartsWith('.')))
                {
                    videos.Add((full, string.Join('/', inArchive), file.Length));
                }
            }
        }

        return new Inspection(null, videos);
    }

    private static long FolderBytes(string root)
    {
        try
        {
            return new DirectoryInfo(root)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
                .Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Joins <c>Film.mkv.001</c>, <c>.002</c>… into <c>Film.mkv</c>; null when a piece in the run is missing.</summary>
    private static async Task<(string, long)?> JoinAsync(string savePath, string name, IReadOnlyList<string> pieces, CancellationToken cancellationToken)
    {
        var target = Path.Combine(savePath, name);
        var ordered = pieces
            .Select(piece => (Piece: piece, Number: int.Parse(Path.GetExtension(piece)[1..], NumberStyles.None, CultureInfo.InvariantCulture)))
            .OrderBy(piece => piece.Number)
            .ToList();
        // Posters count from .000 or from .001; either way the run has no gap.
        if (ordered.Count == 0 || ordered[0].Number > 1
            || ordered.Where((piece, i) => piece.Number != ordered[0].Number + i).Any()
            || ordered.Any(piece => !File.Exists(Path.Combine(savePath, piece.Piece))))
        {
            return null;
        }

        var joining = UsenetWorkspace.BuildingPath(savePath, name);
        await using (var output = new FileStream(joining, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            foreach (var (piece, _) in ordered)
            {
                await using var input = new FileStream(Path.Combine(savePath, piece), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
                await input.CopyToAsync(output, cancellationToken);
            }
        }

        File.Move(joining, target, overwrite: true);
        return (name, new FileInfo(target).Length);
    }

    /// <summary>Every file par2 may find blocks in: what was fetched, and a copy par2 set aside, never its own files or ours.</summary>
    private static List<string> DataFiles(string savePath) =>
        Directory.EnumerateFiles(savePath, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith('.'))
            .Where(path => !Path.GetExtension(path).Equals(".par2", StringComparison.OrdinalIgnoreCase))
            .Where(path => !Path.GetFileName(path).Equals(UsenetWorkspace.NzbFile, StringComparison.OrdinalIgnoreCase))
            .Where(path => new FileInfo(path).LinkTarget is null)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>The release's par2 files in a folder, never a hidden one or a link.</summary>
    private static List<string> ParityFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith('.'))
            .Where(path => Path.GetExtension(path).Equals(".par2", StringComparison.OrdinalIgnoreCase))
            .Where(path => new FileInfo(path).LinkTarget is null)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Brings the release's files back from the repair folder and removes it. Only a plain file with a
    /// plain name comes back (par2 writes nothing else there that is any use); anything else is deleted.
    /// </summary>
    private static void RestoreFromRepairFolder(string savePath)
    {
        var room = new DirectoryInfo(Path.Combine(savePath, UsenetWorkspace.RepairFolder));
        if (!room.Exists)
        {
            return;
        }

        foreach (var entry in room.EnumerateFileSystemInfos())
        {
            if (entry is FileInfo file && file.LinkTarget is null && ParityNames.IsPlainName(file.Name))
            {
                file.MoveTo(Path.Combine(savePath, file.Name), overwrite: true);
            }
        }

        room.Delete(recursive: true);
    }

    /// <summary>What a stopped or set-aside step leaves tidy: the release's files where they belong, no half extraction.</summary>
    private void Tidy(string savePath)
    {
        try
        {
            RestoreFromRepairFolder(savePath);
            var unpack = Path.Combine(savePath, UsenetWorkspace.UnpackFolder);
            if (Directory.Exists(unpack))
            {
                Directory.Delete(unpack, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder may be going with the download. The next step on it, if there is one, starts
            // by doing this again.
            logger.LogWarning(ex, "A stopped Usenet step could not tidy its working files.");
        }
    }

    /// <summary>
    /// The videos a finished step recorded, if the record is one this module could have written: every
    /// line a contained relative path to a video under no hidden name, naming a plain file that is
    /// there. Anything else is not trusted, and the step is decided afresh.
    /// </summary>
    private List<(string RelativePath, long Size)>? ReadKept(string savePath)
    {
        var lines = UsenetWorkspace.ReadLines(savePath, UsenetWorkspace.UnpackedFile);
        if (lines.Count == 0)
        {
            return null;
        }

        var root = Path.GetFullPath(savePath) + Path.DirectorySeparatorChar;
        var kept = new List<(string, long)>();
        foreach (var relative in lines.Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(Path.Combine(savePath, relative));
            if (!ArchiveListing.IsContainedPath(relative)
                || !NzbPolicy.IsVideo(relative)
                || relative.Split('/', '\\').Any(segment => segment.StartsWith('.'))
                || !Path.GetFullPath(info.FullName).StartsWith(root, StringComparison.Ordinal)
                || !info.Exists
                || info.LinkTarget is not null)
            {
                logger.LogWarning("A Usenet download's record of the videos it kept was not one to trust; the step runs again.");
                File.Delete(Path.Combine(savePath, UsenetWorkspace.UnpackedFile));
                return null;
            }

            kept.Add((relative, info.Length));
        }

        return kept;
    }

    private async Task ApplyAsync(Guid id, string savePath, UsenetPhase phase, Outcome outcome, CancellationToken cancellationToken)
    {
        // Read afresh: the step may have run for an hour, and an operator may have removed the download meanwhile.
        var task = await store.LoadAsync(id, cancellationToken);
        if (task is null || task.State != DownloadState.Downloading || task.UsenetPhase != phase)
        {
            logger.LogInformation("A Usenet download changed while it was being finished; its result is set aside.");
            Tidy(savePath);
            return;
        }

        var historyBefore = task.History.Count;
        var now = DateTimeOffset.UtcNow;
        if (outcome.Failure is { } reason)
        {
            await store.FailAsync(task, historyBefore, reason, cancellationToken);
            return;
        }

        if (outcome.NextPhase is { } next)
        {
            task.EnterUsenetPhase(next, outcome.Trigger!, outcome.Note, now);
            await store.PersistAsync(task, historyBefore, [], cancellationToken);
            return;
        }

        if (outcome.Trigger is { } trigger)
        {
            task.RecordUsenetStep(trigger, outcome.Note!, now);
        }

        // Written before anything is removed, so a stop between here and the row's update finishes the
        // same way instead of looking for archives that are already gone.
        var videos = outcome.Videos!;
        UsenetWorkspace.WriteUnpacked(task.SavePath, videos.Select(video => video.RelativePath));
        var keep = videos.Select(video => video.RelativePath).Append(UsenetWorkspace.NzbFile).Append(UsenetWorkspace.UnpackedFile).ToHashSet(StringComparer.Ordinal);
        store.Discard(task.SavePath, keep);
        await store.CompleteAsync(task, historyBefore, videos, cancellationToken);
        store.Discard(task.SavePath, videos.Select(video => video.RelativePath).Append(UsenetWorkspace.NzbFile).ToHashSet(StringComparer.Ordinal));
    }

    private static string JoinedNote(int count) => $"Joined {Plural(count, "video file", "video files")} from its pieces.";

    private static string Plural(int count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");
}
