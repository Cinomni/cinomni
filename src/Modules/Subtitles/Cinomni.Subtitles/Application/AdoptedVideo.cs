using Cinomni.Import.Contracts;
using Cinomni.Library.Contracts;
using Cinomni.Subtitles.Files;

namespace Cinomni.Subtitles.Application;

/// <summary>Whether a video is in a folder Cinomni only reads, so that no subtitle may be written beside it.</summary>
internal static class AdoptedVideo
{
    /// <summary>
    /// Asked of the folder as well as of the file: one that Cinomni imported lies in an adopted folder when
    /// the library moved away and the folder it left was adopted.
    /// </summary>
    public static async Task<bool> IsAdoptedAsync(
        this IAdoptedFiles? adopted, MediaVersionSummary version, CancellationToken cancellationToken) =>
        version.Origin == MediaFileOrigin.Adopted
        || (adopted is not null && await adopted.IsProtectedAsync(version.FullPath, cancellationToken));

    /// <summary>
    /// Why nothing may be written beside the video now, as the end of a sentence, or null when it may. Asked
    /// right before a write: searching and analyzing take long enough for a folder to be adopted, or for its
    /// disk to go away and leave an empty folder of the same name.
    /// </summary>
    public static async Task<string?> WhyNothingIsWrittenBesideAsync(
        this IAdoptedFiles? adopted, MediaVersionSummary version, ISubtitleFileStore fileStore, CancellationToken cancellationToken) =>
        !fileStore.HasVideo(version.FullPath) ? "the video is not where the library has it"
        : await adopted.IsAdoptedAsync(version, cancellationToken) ? "Cinomni only reads the folder of this video"
        : adopted is not null && !await adopted.IsLibraryInPlaceAsync(cancellationToken) ? "the library folder is not the one on record"
        : null;
}
