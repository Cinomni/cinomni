using System.Text.RegularExpressions;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// What a scan leaves out of a library folder by name. Stricter about what counts as an extra than
/// <see cref="ImportFileFilter"/>, which reads the folders of one download: here every title has a folder
/// of its own, and matching a word inside one would leave out "The Interview" and all of "Trailer Park
/// Boys" without anybody being told. Only a folder whose whole name says extras is one.
/// </summary>
public sealed class LibraryFolderFilter(ImportOptions options)
{
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "#recycle", "@Recycle", "$RECYCLE.BIN", "lost+found", "System Volume Information",
    };

    private static readonly HashSet<string> ExtraFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sample", "samples", "extra", "extras", "bonus", "bonus features", "special features", "featurette", "featurettes",
        "trailer", "trailers", "teaser", "teasers", "interviews", "bloopers", "outtakes", "behind the scenes",
        "deleted scenes", "making of", "screens", "proof", "subs", "subtitles",
    };

    private static readonly Regex WordSeparator = new(
        @"[ ._-]+",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    /// <summary>A sample or an extra kept beside the film: the whole name, or the mark at its end.</summary>
    private static readonly Regex ExtraFile = new(
        @"(?:^|[ ._-])sample$|^sample[ ._-]|^trailer\d*$"
        + @"|-(?:trailer|teaser|featurette|behindthescenes|deleted|deletedscene|interview|bloopers?)\d*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    public bool IsSkippedFolder(string name) =>
        name.StartsWith('.')
        || SystemFolders.Contains(name)
        || string.Equals(name, options.RecycleFolderName, StringComparison.OrdinalIgnoreCase)
        || ExtraFolders.Contains(WordSeparator.Replace(name, " ").Trim());

    /// <summary>
    /// Hidden files, everything that is not a video container, and extras. A partial download
    /// (<c>film.mkv.part</c>, <c>film.mkv.!qB</c>) is not a video container by its extension, which is
    /// the one reading every downloader agrees on.
    /// </summary>
    public bool IsSkippedFile(string name)
    {
        if (name.StartsWith('.') || !options.VideoExtensions.Contains(Path.GetExtension(name)))
        {
            return true;
        }

        try
        {
            return ExtraFile.IsMatch(Path.GetFileNameWithoutExtension(name));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
