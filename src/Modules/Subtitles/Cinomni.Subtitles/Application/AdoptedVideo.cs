using Cinomni.Import.Contracts;
using Cinomni.Library.Contracts;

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
}
