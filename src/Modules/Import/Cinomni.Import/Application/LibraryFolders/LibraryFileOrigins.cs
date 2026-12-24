using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Says whose the files are that a scan found where Cinomni has imported to. A place says nothing: anybody can
/// put another file under the name of an imported one. The content does, compared with what every import wrote
/// down about what it landed.
/// <para>
/// One that no import landed is the household's from then on, and is neither deleted with its title nor set
/// aside for an upgrade. While an import for its title has not ended there may be a landing it has not written
/// down yet, so the file waits for the next scan.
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

        var record = await landed.ReadAsync(
            [.. questions.Select(finding => finding.FullPath)], [.. questions.SelectMany(AssetsOf).Distinct()], cancellationToken);
        var underWay = await landed.FindWorksUnderWayAsync(
            [.. questions.Select(WorkOf).OfType<Guid>().Distinct()], cancellationToken);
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
    /// A file that an import is on record for, or its row says is one, and whose content is not the one the
    /// row knows.
    /// </summary>
    private static bool HasOtherContent(LibraryFinding finding) =>
        finding.Inspection?.Fingerprint is { } fingerprint
        && !(finding.Row is { Origin: LibraryFileOrigin.Imported } row && row.Fingerprint == fingerprint)
        && finding.Kind switch
        {
            FindingKind.Recognised or FindingKind.New => finding.Held?.Origin == MediaFileOrigin.Imported,
            FindingKind.Changed or FindingKind.Returned => finding.Row?.Origin == LibraryFileOrigin.Imported,
            _ => false,
        };

    private static IReadOnlyList<Guid> AssetsOf(LibraryFinding finding) =>
        [.. new[] { finding.Held?.AssetId, finding.Row?.AssetId }.OfType<Guid>()];

    private static Guid? WorkOf(LibraryFinding finding) => finding.Row?.WorkId ?? finding.Held?.WorkId;

    private async Task DecideAsync(
        LibraryFinding finding, LandedRecord record, IReadOnlySet<Guid> underWay, CancellationToken cancellationToken)
    {
        var fingerprint = (finding.Inspection?.Fingerprint ?? finding.Row?.Fingerprint)!;
        var isLanded = record.Holds(finding.FullPath, AssetsOf(finding), fingerprint);
        if (isLanded != true && WorkOf(finding) is { } workId)
        {
            if (underWay.Contains(workId))
            {
                finding.Kind = FindingKind.Settling;
                return;
            }

            isLanded = await landed.IsLandedAsync(finding.FullPath, AssetsOf(finding), workId, fingerprint, cancellationToken: cancellationToken);
        }

        if (IsReplaced(finding))
        {
            finding.Origin = isLanded == false ? LibraryFileOrigin.Adopted : null;
            return;
        }

        // Nothing on record to compare with: what the library plays from here is still taken for what it was
        // registered as, and another file than the one the row knows is not.
        finding.Origin = isLanded ?? finding.Kind == FindingKind.Recognised ? LibraryFileOrigin.Imported : LibraryFileOrigin.Adopted;
        if (finding is { Kind: FindingKind.Recognised, Origin: LibraryFileOrigin.Adopted })
        {
            // Known to the library by the media of the file that was here before.
            finding.Inspection = await inspector.AnalyseAsync(finding.FullPath, fingerprint, cancellationToken);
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
