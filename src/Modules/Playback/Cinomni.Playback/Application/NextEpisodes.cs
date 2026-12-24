using Cinomni.Catalog.Contracts;
using Cinomni.Playback.Contracts;

namespace Cinomni.Playback.Application;

/// <summary>
/// Which episode comes next, decided from the episode order, the file each episode plays and the viewer's
/// progress — pure, so the rules are tested without a database. Every list is one class of episodes (the
/// numbered seasons, or the specials): specials only follow specials.
/// </summary>
public static class NextEpisodes
{
    /// <param name="Anchored">The viewer has watched something of this list; false when the answer is only the first episode.</param>
    public sealed record Choice(EpisodeSummary Episode, Guid AssetId, long ResumePositionTicks, bool IsNextUp, bool Anchored, DateTimeOffset? AnchorAt);

    /// <summary>
    /// The episode to offer a viewer who is following the series: the one they were last in while it is
    /// unfinished; else the first one after it that has a file and is not finished (the one a multi-episode
    /// file covers is not "after" it); else the first unfinished one with a file; else none. A viewer who has
    /// watched nothing is offered the first episode with a file.
    /// </summary>
    public static Choice? NextUp(
        IReadOnlyList<EpisodeSummary> ordered,
        IReadOnlyDictionary<Guid, Guid> assetByUnit,
        IReadOnlyDictionary<Guid, PlaybackProgressView> progressByAsset)
    {
        var slots = Slots(ordered, assetByUnit);
        if (slots.Count == 0)
        {
            return null;
        }

        var touched = slots
            .Select(s => progressByAsset.TryGetValue(s.AssetId, out var p) ? (Slot: s, Progress: p) : default)
            .Where(x => x.Progress is { } p && (p.Played || p.Resumable))
            .OrderByDescending(x => x.Progress!.UpdatedAt)
            .ToList();
        // The unfinished episode last watched comes first, even when a later one was finished since.
        var anchor = touched.FirstOrDefault(x => x.Progress!.Resumable);
        if (anchor.Progress is null)
        {
            anchor = touched.FirstOrDefault();
        }

        if (anchor.Progress is null)
        {
            var first = slots.FirstOrDefault(s => !IsPlayed(s, progressByAsset)) ?? slots[0];
            return Offer(first, progressByAsset, isNextUp: false, anchored: false, null);
        }

        if (anchor.Progress.Resumable)
        {
            return Offer(anchor.Slot, progressByAsset, isNextUp: false, anchored: true, touched[0].Progress!.UpdatedAt);
        }

        var after = slots.FirstOrDefault(s =>
            s.Index > anchor.Slot.LastIndex && s.AssetId != anchor.Slot.AssetId && !IsPlayed(s, progressByAsset));
        after ??= slots.FirstOrDefault(s => s.AssetId != anchor.Slot.AssetId && !IsPlayed(s, progressByAsset));
        return after is null ? null : Offer(after, progressByAsset, isNextUp: true, anchored: true, anchor.Progress.UpdatedAt);
    }

    /// <summary>
    /// The next episode with a file after the one this file plays, finished or not: what an end-of-episode
    /// card offers. Null for the last one, and for a file that plays none of the episodes in the list.
    /// </summary>
    public static Choice? After(
        IReadOnlyList<EpisodeSummary> ordered,
        IReadOnlyDictionary<Guid, Guid> assetByUnit,
        Guid assetId,
        IReadOnlyCollection<Guid> assetUnitIds,
        IReadOnlyDictionary<Guid, PlaybackProgressView> progressByAsset)
    {
        var last = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (assetUnitIds.Contains(ordered[i].Id.Value))
            {
                last = i;
            }
        }

        if (last < 0)
        {
            return null;
        }

        var next = Slots(ordered, assetByUnit).FirstOrDefault(s => s.Index > last && s.AssetId != assetId);
        return next is null ? null : Offer(next, progressByAsset, isNextUp: true, anchored: true, null);
    }

    /// <summary>
    /// The episode with a file just before the one this file plays, finished or not: what the player's
    /// "previous episode" button goes to. Null for the first one, and for a file that plays none of the list.
    /// </summary>
    public static Choice? Before(
        IReadOnlyList<EpisodeSummary> ordered,
        IReadOnlyDictionary<Guid, Guid> assetByUnit,
        Guid assetId,
        IReadOnlyCollection<Guid> assetUnitIds,
        IReadOnlyDictionary<Guid, PlaybackProgressView> progressByAsset)
    {
        var first = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (assetUnitIds.Contains(ordered[i].Id.Value))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return null;
        }

        var previous = Slots(ordered, assetByUnit).LastOrDefault(s => s.LastIndex < first && s.AssetId != assetId);
        return previous is null ? null : Offer(previous, progressByAsset, isNextUp: false, anchored: true, null);
    }

    private sealed record Slot(EpisodeSummary Episode, Guid AssetId, int Index, int LastIndex);

    /// <summary>One slot per file, at its first episode: a file that plays two episodes is offered once.</summary>
    private static List<Slot> Slots(IReadOnlyList<EpisodeSummary> ordered, IReadOnlyDictionary<Guid, Guid> assetByUnit)
    {
        var lastIndexOf = new Dictionary<Guid, int>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (assetByUnit.TryGetValue(ordered[i].Id.Value, out var asset))
            {
                lastIndexOf[asset] = i;
            }
        }

        var slots = new List<Slot>();
        var seen = new HashSet<Guid>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (assetByUnit.TryGetValue(ordered[i].Id.Value, out var asset) && seen.Add(asset))
            {
                slots.Add(new Slot(ordered[i], asset, i, lastIndexOf[asset]));
            }
        }

        return slots;
    }

    private static bool IsPlayed(Slot slot, IReadOnlyDictionary<Guid, PlaybackProgressView> progress) =>
        progress.TryGetValue(slot.AssetId, out var p) && p.Played;

    private static Choice Offer(
        Slot slot, IReadOnlyDictionary<Guid, PlaybackProgressView> progress, bool isNextUp, bool anchored, DateTimeOffset? anchorAt) =>
        new(
            slot.Episode,
            slot.AssetId,
            progress.TryGetValue(slot.AssetId, out var p) && p.Resumable ? p.PositionTicks : 0,
            isNextUp,
            anchored,
            anchorAt);
}
