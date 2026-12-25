using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Says whose the files are that a scan found where Cinomni has imported to. A place says nothing: anybody can
/// put another file under the name of an imported one. The content does, compared with what every import wrote
/// down about what it landed.
/// <para>
/// One that no import is known to have landed is the household's from then on, and is neither deleted with its
/// title nor set aside for an upgrade. That is so as well where nothing is on record to compare with: a scan
/// sees what is there now, which is no proof of who put it there. A file at a place where an import that has
/// not ended was about to land one waits for the next scan.
/// </para>
/// </summary>
public sealed class LibraryFileOrigins(LandedFiles landed, LibraryFileInspector inspector, ICatalogQuery catalog)
{
    public async Task DecideAsync(LibraryRoot root, IReadOnlyList<LibraryFinding> findings, CancellationToken cancellationToken)
    {
        if (root.Kind != LibraryRootKind.Managed)
        {
            return;
        }

        foreach (var finding in findings.Where(finding => IsReplaced(finding) && finding.IsMoved))
        {
            finding.Origin = LibraryFileOrigin.Adopted;
        }

        var questions = findings.Where(IsInQuestion).ToList();
        if (questions.Count == 0)
        {
            return;
        }

        // In this order: an import that ends in between has then either still written down what it was about to
        // do, or already what it did.
        List<string> paths = [.. questions.Select(finding => finding.FullPath)];
        var underWay = (await landed.FindLandingsUnderWayAsync(paths, cancellationToken))
            .Select(landing => landing.Path)
            .ToHashSet(StringComparer.Ordinal);
        var record = await landed.ReadAsync(paths, [.. questions.SelectMany(AssetsOf).Distinct()], cancellationToken);
        foreach (var finding in questions)
        {
            await DecideAsync(finding, record, underWay, cancellationToken);
        }
    }

    /// <summary>
    /// Stops counting on a file the library does not play any more: it stays where it is, as an older copy of
    /// its title, or left out together with the title that was removed. False when the library still plays it.
    /// </summary>
    public static bool LetGo(LibraryFile file, AssetStanding standing)
    {
        switch (standing)
        {
            case AssetStanding.Replaced:
                file.MarkDuplicate(
                    LibraryDuplicateKind.OtherQuality, null, LibraryReasons.Replaced, "The library plays another file since. This one was left where it is.");

                // The asset it had stays with the title. Should somebody give this file to another title, it
                // must not take that one's along.
                file.StartNewAsset();
                return true;
            case AssetStanding.Removed:
                file.LoseWork("The title was removed from the library.");
                return true;
            default:
                return false;
        }
    }

    /// <summary>The same for an import's file that no scan had met while it played.</summary>
    /// <param name="file">Its row, which is new.</param>
    /// <param name="held">What the library had it as.</param>
    /// <param name="work">The title it had it for; null when that is not in the catalogue any more.</param>
    public static void LetGo(LibraryFile file, TrackedMediaFile held, WorkSummary? work)
    {
        if (work is null)
        {
            file.LinkWork(held.WorkId);
            LetGo(file, AssetStanding.Removed);
            return;
        }

        file.Recognise(
            file.AssetId, file.AssetRevision, held.WorkId, held.UnitIds, LibraryFileOrigin.Imported, LibraryMatchSession.TargetOf(work));
        LetGo(file, AssetStanding.Replaced);
    }

    private static bool IsInQuestion(LibraryFinding finding) =>
        (IsReplaced(finding) && !finding.IsMoved) || HasOtherContent(finding);

    /// <summary>
    /// A file that is there although another has replaced it: it could not be set aside, or somebody took it out
    /// of the recycle folder. Under a new name nothing tells the two apart, so it is theirs.
    /// </summary>
    private static bool IsReplaced(LibraryFinding finding) => finding is
    {
        Kind: FindingKind.Unchanged,
        Row: { State: LibraryFileState.Registered, Origin: LibraryFileOrigin.Imported, Fingerprint: not null },
        Standing: AssetStanding.Replaced,
    };

    /// <summary>
    /// A file that an import is on record for, or its row says is one, and that is not certainly the one the
    /// row knows. The same beginning and size written at another time may be another film behind it.
    /// </summary>
    private static bool HasOtherContent(LibraryFinding finding) =>
        ContentOf(finding) is { } content
        && !(finding.Row is { Origin: LibraryFileOrigin.Imported } row
            && row.Fingerprint == content.Fingerprint
            && row.ModifiedAt == content.WrittenAt)
        && finding.Kind switch
        {
            FindingKind.Recognised or FindingKind.New => finding.Held?.Origin == MediaFileOrigin.Imported,
            FindingKind.Changed or FindingKind.Returned => finding.Row?.Origin == LibraryFileOrigin.Imported,
            FindingKind.Unchanged => finding is { IsMoved: true, Row.Origin: LibraryFileOrigin.Imported },
            _ => false,
        };

    /// <summary>What the scan read, or what it had no reason to read again because nothing about it changed.</summary>
    private static FileContent? ContentOf(LibraryFinding finding) =>
        (finding.Inspection?.Fingerprint ?? finding.Row?.Fingerprint) is { } fingerprint
            ? new FileContent(fingerprint, finding.Entry.ModifiedAt)
            : null;

    private static IReadOnlyList<Guid> AssetsOf(LibraryFinding finding) =>
        [.. new[] { finding.Held?.AssetId, finding.Row?.AssetId }.OfType<Guid>()];

    private async Task DecideAsync(
        LibraryFinding finding, LandedRecord record, IReadOnlySet<string> underWay, CancellationToken cancellationToken)
    {
        var content = ContentOf(finding)!;
        var isLanded = record.Holds(finding.FullPath, AssetsOf(finding), content);
        if (!isLanded && underWay.Contains(finding.FullPath))
        {
            finding.Kind = FindingKind.Settling;
            return;
        }

        if (IsReplaced(finding))
        {
            finding.Origin = isLanded ? null : LibraryFileOrigin.Adopted;
            return;
        }

        finding.Origin = isLanded ? LibraryFileOrigin.Imported : LibraryFileOrigin.Adopted;
        if (finding.Origin == LibraryFileOrigin.Adopted
            && (finding.Kind == FindingKind.Recognised || finding is { Inspection.IsSameContent: true, LeftBehindAt: null }))
        {
            // Known by the media of the file that was here before, and nothing proves that it still is that one.
            // A library that was copied to another place is the exception: whoever copied it changed its dates.
            finding.Inspection = await inspector.AnalyseAsync(finding.FullPath, content.Fingerprint, cancellationToken);
        }
        else if (finding is { Kind: FindingKind.New, Origin: LibraryFileOrigin.Imported, Held: { } held })
        {
            // Asked now, and not of what the scan knew when it began: a title that was removed meanwhile must
            // not come back with its file.
            finding.HeldWork = await catalog.GetByIdAsync(new WorkId(held.WorkId), cancellationToken);
            if (finding.HeldWork is null || held.State == MediaAssetState.Upgraded)
            {
                finding.Kind = FindingKind.LetGo;
            }
        }
    }
}
