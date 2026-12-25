using Cinomni.Import.Contracts;
using Cinomni.Library.Contracts;
using Cinomni.Subtitles.Application;
using Cinomni.Subtitles.Contracts;
using Cinomni.Subtitles.Files;
using Cinomni.Subtitles.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Subtitles.Sync;

/// <summary>
/// Whether a synchronized copy may be written into a folder, and whether one there is still this module's to
/// remove. A copy keeps its name when somebody corrects it by hand, so the name alone proves nothing: it is
/// removed only while it holds exactly what the pass wrote.
/// </summary>
public sealed class SyncedCopies(
    SubtitlesDbContext dbContext,
    ILibraryQuery library,
    ISubtitleFileStore fileStore,
    ILogger<SyncedCopies> logger,
    IAdoptedFiles? adopted = null)
{
    /// <summary>Why no copy may be written beside this subtitle now, as the end of a sentence, or null when it may.</summary>
    public async Task<string?> WhyNotWrittenAsync(SubtitleAsset subtitle, CancellationToken cancellationToken)
    {
        var asset = await library.GetAsync(new MediaAssetId(subtitle.AssetId), cancellationToken);
        var version = asset?.Versions.FirstOrDefault(v => v.Id == asset.Asset.PrimaryVersionId) ?? asset?.Versions.FirstOrDefault();
        if (version is null)
        {
            return "the video is no longer in the library";
        }

        return await adopted.WhyNothingIsWrittenBesideAsync(version, fileStore, cancellationToken);
    }

    /// <summary>
    /// The verdict behind the copy a subtitle plays: the last one applied, since a later one that failed keeps
    /// the copy. Read before a new decision is added.
    /// </summary>
    public Task<SubtitleSyncDecision?> LastAppliedAsync(Guid subtitleId, CancellationToken cancellationToken) =>
        dbContext.SyncDecisions.AsNoTracking()
            .Where(decision => decision.SubtitleAssetId == subtitleId && decision.Outcome == SubtitleSyncOutcome.Applied)
            .OrderByDescending(decision => decision.CreatedAt)
            .ThenByDescending(decision => decision.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Removes a copy nothing plays any more, if it still holds what <paramref name="applied"/> made of the
    /// original.
    /// </summary>
    public Task RemoveAsync(string path, string originalPath, SubtitleFormat format, SubtitleSyncDecision? applied) =>
        RemoveQuietlyAsync(path, originalPath, async () =>
            applied is not null && await fileStore.ReadAsync(originalPath, CancellationToken.None) is { } original
                ? SubtitleSyncAnalyzer.Rewrite(original, format, applied.OffsetMs, applied.Ratio)
                : null);

    /// <summary>Removes a copy a pass has just written and nothing took, if it still holds <paramref name="written"/>.</summary>
    public Task RemoveAsync(string path, string originalPath, byte[] written) =>
        RemoveQuietlyAsync(path, originalPath, () => Task.FromResult<byte[]?>(written));

    /// <summary>
    /// Not cancellable, and never throws: it tidies up after a commit, or after a pass that is already on its
    /// way out, and a leftover copy is untidy, not wrong.
    /// </summary>
    private async Task RemoveQuietlyAsync(string path, string originalPath, Func<Task<byte[]?>> readWrittenAsync)
    {
        try
        {
            if (await fileStore.ReadAsync(path, CancellationToken.None) is not { } held)
            {
                return;
            }

            if (adopted is not null && await adopted.IsProtectedAsync(path, CancellationToken.None))
            {
                logger.LogInformation("The synchronized copy {Path} is no longer used and stays: Cinomni only reads its folder.", path);
                return;
            }

            if (adopted is not null && !await adopted.IsLibraryInPlaceAsync(CancellationToken.None))
            {
                logger.LogInformation("The synchronized copy {Path} is no longer used and stays: the library folder is not the one on record.", path);
                return;
            }

            if (await readWrittenAsync() is not { } written || !held.AsSpan().SequenceEqual(written))
            {
                logger.LogInformation(
                    "The synchronized copy {Path} is no longer used and stays: it is not known to hold only what Cinomni wrote.", path);
                return;
            }

            await fileStore.DeleteSyncedAsync(path, originalPath, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A synchronized subtitle copy no longer used could not be removed.");
        }
    }
}
