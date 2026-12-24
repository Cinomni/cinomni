using Cinomni.Subtitles.Application;
using Cinomni.Subtitles.Contracts;

namespace Cinomni.Subtitles.Files;

/// <summary>What the name of a subtitle file somebody keeps beside a video says about it.</summary>
/// <param name="Language">Two letters, or <see cref="Unknown"/> when the name gives none.</param>
public sealed record StoredSidecar(string Path, string Language, bool Forced, bool HearingImpaired, SubtitleFormat Format)
{
    /// <summary>The standard code for a language nobody stated.</summary>
    public const string Unknown = "und";

    /// <summary>
    /// Reads <c>&lt;video name&gt;[.language][.forced][.sdh].&lt;ext&gt;</c>. Null when the file is not a text
    /// subtitle, or its name carries a part that means nothing here: that part is most likely the rest of
    /// another video's name.
    /// </summary>
    public static StoredSidecar? Read(string videoPath, string path)
    {
        var name = System.IO.Path.GetFileName(path);
        var stem = System.IO.Path.GetFileNameWithoutExtension(videoPath);
        if (stem.Length == 0 || !name.StartsWith(stem, StringComparison.Ordinal))
        {
            return null;
        }

        SubtitleFormat? format = System.IO.Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".srt" => SubtitleFormat.Srt,
            ".ass" or ".ssa" => SubtitleFormat.Ass,
            ".vtt" => SubtitleFormat.Vtt,
            _ => null,
        };
        var tail = System.IO.Path.GetFileNameWithoutExtension(name);
        if (format is null || tail.Length < stem.Length || (tail.Length > stem.Length && tail[stem.Length] != '.'))
        {
            return null;
        }

        string? language = null;
        var forced = false;
        var hearingImpaired = false;
        foreach (var part in tail[stem.Length..].Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "forced":
                    forced = true;
                    break;
                // "hi" is also Hindi: it is the language only when the name gives no other.
                case "hi" when language is not null:
                case "sdh" or "cc":
                    hearingImpaired = true;
                    break;
                case "default" or "full":
                    break;
                default:
                    if (language is not null || LanguageCodes.TwoLetter(part) is not { } known)
                    {
                        return null;
                    }

                    language = known;
                    break;
            }
        }

        return new StoredSidecar(path, language ?? Unknown, forced, hearingImpaired, format.Value);
    }
}
