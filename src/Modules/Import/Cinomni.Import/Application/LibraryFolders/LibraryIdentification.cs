using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Identifies files and turns the outcome into a state: a confident one that nothing else holds is
/// <c>Matched</c>, a copy is a <c>Duplicate</c>, and everything else waits for a person with its reason.
/// Shared by the scan, by "match again" and by an administrator's own choice, so that a file ends the same
/// way whoever asked.
/// </summary>
public sealed class LibraryIdentification(
    LibraryNameReader names,
    ILibraryFileReader reader,
    LibraryRivals rivals,
    LibraryFolderOptions options)
{
    public void ReadName(LibraryFinding finding) => finding.Name ??= names.Read(finding.Entry.RelativePath);

    /// <summary>Asks what each file is that needs asking. Outside any transaction: it may wait for a provider.</summary>
    internal async Task IdentifyAsync(
        LibraryRoot root, LibraryMatchSession session, IEnumerable<LibraryFinding> findings, CancellationToken cancellationToken)
    {
        foreach (var finding in findings.Where(NeedsIdentifying))
        {
            finding.Name ??= names.Read(finding.Row?.RelativePath ?? finding.Entry.RelativePath);
            var reading = finding.Name;
            finding.Match = await session.MatchAsync(
                reading.Name,
                () => ReadNfoAsync(root, session, finding.Entry.RelativePath, reading, cancellationToken),
                cancellationToken);
        }
    }

    private static bool NeedsIdentifying(LibraryFinding finding)
    {
        if (finding.Inspection?.Problem is not null || finding.Row?.MatchLocked == true)
        {
            return false;
        }

        return finding.Kind switch
        {
            FindingKind.New or FindingKind.Unidentified => true,
            FindingKind.Changed => finding.Row!.State == LibraryFileState.Failed || LibraryReasons.IsTransient(finding.Row.Reason),
            FindingKind.Returned => finding.Row!.Confidence != LibraryMatchConfidence.High,
            // A file that got a better name since the last scan gets another chance.
            FindingKind.Unchanged => finding.IsMoved && finding.Row!.State is LibraryFileState.Matched or LibraryFileState.NeedsReview,
            _ => false,
        };
    }

    /// <summary>Applies what was found out about a file to its row.</summary>
    internal async Task SettleAsync(
        LibraryMatchSession session, LibraryFile file, LibraryFinding finding, CancellationToken cancellationToken)
    {
        if (finding.Name is { } reading)
        {
            file.RecordName(reading.Name);
        }

        if (finding.Inspection is { Problem: { } problem } inspection)
        {
            file.MarkFailed(problem, inspection.Detail);
            return;
        }

        if (finding.Match is { } match)
        {
            file.Propose(match);
            if (!match.IsConfident && !file.MatchLocked)
            {
                file.MarkNeedsReview(match.Reason ?? LibraryReasons.NoCandidate, match.Detail);
                return;
            }
        }

        await SettleAsync(file, session.FindWork, cancellationToken);
    }

    /// <summary>Gives a file whose title is known its state: accepted as a proposal, a copy, or incomplete.</summary>
    internal async Task SettleAsync(
        LibraryFile file, Func<Guid, Catalog.Contracts.WorkSummary?> findWork, CancellationToken cancellationToken)
    {
        if (!file.MatchLocked && file.Confidence != LibraryMatchConfidence.High)
        {
            file.MarkNeedsReview(file.Reason ?? LibraryReasons.NoCandidate, file.Detail);
            return;
        }

        if (!HasNumbering(file))
        {
            file.MarkNeedsReview(LibraryReasons.EpisodeUnknown, "The name does not say which episode it is.");
            return;
        }

        var workHasFiles = file.WorkId is { } workId && findWork(workId)?.HasAsset == true;
        var rival = await rivals.FindAsync(file, workHasFiles, cancellationToken: cancellationToken);
        if (rival is null)
        {
            if (file.State != LibraryFileState.Matched)
            {
                file.MarkMatched();
            }
        }
        else if (!rival.CoversEverything)
        {
            AskAbout(file, LibraryReasons.EpisodesOverlap, $"It holds episodes the library has and others it does not. {rival.Detail}");
        }
        else if (file.State != LibraryFileState.Duplicate)
        {
            file.MarkDuplicate(rival.Kind, rival.File?.Id, LibraryReasons.ExtraCopy, rival.Detail);
        }
    }

    /// <summary>
    /// Every scan looks again at a file whose state depends on another one. When the answer is the same,
    /// there is nothing to write.
    /// </summary>
    private static void AskAbout(LibraryFile file, string reason, string detail)
    {
        if (file.State != LibraryFileState.NeedsReview
            || file.Reason != reason
            || file.Detail != Text.Truncate(detail, LibraryFile.DetailMaxLength))
        {
            file.MarkNeedsReview(reason, detail);
        }
    }

    internal void Describe(LibraryFile file, LibraryFinding finding)
    {
        ReadName(finding);
        file.RecordName(finding.Name!.Name);
    }

    private static bool HasNumbering(LibraryFile file) =>
        file.Kind == LibraryFileKind.Movie
        || (file.SeasonNumber is not null && file.EpisodeNumbers.Length > 0)
        || file.AbsoluteNumbers.Length > 0
        || file.AirDate is not null;

    /// <summary>
    /// The ids in the .nfo of a title: the one named like the film, the one of its own folder, or the one
    /// of the series' folder. A folder that holds several films has no .nfo that speaks for all of them.
    /// </summary>
    private async Task<IReadOnlyList<LibraryExternalId>> ReadNfoAsync(
        LibraryRoot root, LibraryMatchSession session, string relativePath, LibraryPathReading reading, CancellationToken cancellationToken)
    {
        List<string> places = [];
        if (reading.Name.Kind == LibraryFileKind.Movie)
        {
            places.Add(Path.ChangeExtension(relativePath, ".nfo"));
            if (reading.TitleFolder is not null)
            {
                places.Add($"{reading.TitleFolder}/movie.nfo");
            }
        }
        else if (reading.TitleFolder is not null)
        {
            places.Add($"{reading.TitleFolder}/tvshow.nfo");
        }

        foreach (var place in places)
        {
            if (!session.NfoIds.TryGetValue(place, out var ids))
            {
                var content = await reader.ReadSmallFileAsync(root.FullPathOf(place), options.MaxNfoBytes, cancellationToken);
                ids = content is null ? [] : LibraryNfo.ReadIds(content, reading.Name.Kind);
                session.NfoIds[place] = ids;
            }

            if (ids.Count > 0)
            {
                return ids;
            }
        }

        return [];
    }
}
