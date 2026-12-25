using Cinomni.Acquisition.Contracts;
using Cinomni.Decision.Contracts;
using Cinomni.Decision.Evaluation;
using Cinomni.Decision.Persistence;
using Cinomni.Discovery.Contracts;

namespace Cinomni.Decision.Application;

/// <summary>
/// Passes over a release that was imported before and would better nothing if it were taken again. A release may
/// promise more than its picture has. Measured against the file it left, its name would look better at every
/// search, and it would be downloaded again each time.
/// <para>
/// What counts is what its file turned out to be, so one whose file was lost and replaced by something poorer is
/// welcome again. Two that both promise too much cannot take turns for ever: each is taken again only over a file
/// worse than its own. Where that is not known, the release is passed over.
/// </para>
/// </summary>
internal sealed class ImportedReleases(
    AcquisitionProfile profile,
    IReadOnlyDictionary<Guid, CurrentRelease> held,
    IReadOnlyList<ImportedRelease> imported,
    IReadOnlyDictionary<(Guid AssetId, Guid UnitId), CurrentRelease> files)
{
    // As long as Acquisition keeps them.
    private const int ReleaseGuidMaxLength = 500;
    private const int ReleaseTitleMaxLength = 500;

    /// <param name="held">What the library has for each requested unit. Empty when a unit has nothing: then all is welcome.</param>
    public static async Task<ImportedReleases> LoadAsync(
        AcquisitionProfile profile,
        IReadOnlyDictionary<Guid, CurrentRelease> held,
        IAcquisitionQuery acquisition,
        CurrentQualityResolver quality,
        CancellationToken cancellationToken)
    {
        var imported = held.Count == 0 ? [] : await acquisition.ListImportedReleasesAsync([.. held.Keys], cancellationToken);
        var assetIds = imported.Select(i => i.AssetId).OfType<Guid>().Distinct().ToList();
        return new ImportedReleases(
            profile, held, imported, await quality.ResolveRegisteredAsync(profile, assetIds, cancellationToken));
    }

    /// <summary>
    /// The reason this release is not worth taking again, or null when it is new or would better something: a
    /// pack is passed over only when that holds for every unit that would otherwise accept it.
    /// </summary>
    public EvaluationReason? Against(ReleaseCandidate candidate, EvaluationOutcome outcome)
    {
        var copies = imported.Where(i => IsSameRelease(i, candidate)).ToList();
        if (copies.Count == 0)
        {
            return null;
        }

        IReadOnlyList<Guid> covered = outcome.Covered.Count > 0 ? outcome.Covered : [.. held.Keys];
        var accepting = covered
            .Where(unitId => held[unitId].Rank < profile.CutoffRank && outcome.Rank > held[unitId].Rank)
            .ToList();

        EvaluationReason? reason = null;
        foreach (var unitId in accepting.Count > 0 ? accepting : covered)
        {
            // The latest import speaks for the release: the same name can have been posted again.
            if (copies.Find(copy => copy.UnitId == unitId) is not { } copy)
            {
                return null;
            }

            var file = copy.AssetId is { } assetId ? files.GetValueOrDefault((assetId, unitId)) : null;
            if (file is not null && file.Rank > held[unitId].Rank)
            {
                return null;
            }

            reason ??= ReasonOf(held[unitId], file);
        }

        return reason;
    }

    /// <summary>By guid, or by its exact name: indexers list the same release under guids of their own, and some change them.</summary>
    private static bool IsSameRelease(ImportedRelease imported, ReleaseCandidate candidate) =>
        string.Equals(imported.ReleaseGuid, Clip(candidate.Guid, ReleaseGuidMaxLength), StringComparison.Ordinal)
        || (!string.IsNullOrWhiteSpace(imported.ReleaseTitle)
            && string.Equals(
                imported.ReleaseTitle, Clip(candidate.Title, ReleaseTitleMaxLength), StringComparison.OrdinalIgnoreCase));

    private static string Clip(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];

    private static EvaluationReason ReasonOf(CurrentRelease current, CurrentRelease? file) => new(
        DecisionEngine.NotImportedBeforeRule,
        "release",
        $"new, or its file > {current.QualityLabel}",
        file is null
            ? "on record as imported before; what its file was is not known"
            : $"imported before, and its file was {file.QualityLabel}",
        ReasonOutcome.Fail,
        RejectionKind.Permanent);
}
