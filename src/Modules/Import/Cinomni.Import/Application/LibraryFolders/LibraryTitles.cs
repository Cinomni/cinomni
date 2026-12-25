using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Decides when two spellings are the same title. A key is what is left after taking out what file names
/// cannot carry or people write either way: case, accents, punctuation, a moved article, dots in initials.
/// Two titles are equal when their keys are; nothing here is a similarity score, because a wrong film
/// accepted without asking is worse than a question.
/// </summary>
internal static class LibraryTitles
{
    private static readonly HashSet<string> Articles = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "el", "la", "los", "las", "le", "les", "der", "die", "das", "il", "lo",
    };

    /// <summary>Names a ripper or a phone gives every file: they say nothing about the title.</summary>
    private static readonly Regex GenericName = new(
        @"^(?:movies?|films?|videos?|main|feature|untitled|(?:title|t|disc|cd|dvd|part|track|vts|mvi|img)? ?\d{0,5}(?: ?t?\d{1,3})?)$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    /// <summary>The comparison key, or null when the text holds no letter or digit at all.</summary>
    public static string? KeyOf(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var text = MoveArticleToTheFront(title.Trim());
        var builder = new StringBuilder(text.Length + 8);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            switch (c)
            {
                case '\'' or '’' or '‘' or '`' or '´' or 'ʼ':
                    // Dropped rather than turned into a space: file names write "Oceans" and "Dont".
                    continue;
                case '&':
                    builder.Append(" and ");
                    continue;
                case 'ß':
                    builder.Append("ss");
                    continue;
                case 'æ' or 'Æ':
                    builder.Append("ae");
                    continue;
                case 'œ' or 'Œ':
                    builder.Append("oe");
                    continue;
                case 'ø' or 'Ø':
                    builder.Append('o');
                    continue;
                case 'ł' or 'Ł':
                    builder.Append('l');
                    continue;
            }

            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        var words = JoinInitials(builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words.Count == 0 ? null : string.Join(' ', words);
    }

    /// <summary>
    /// Whether a file's own title fits the folder it is in: it says the same, or less, or the same behind
    /// one word (the group name some releases put first). More words after the title are another film:
    /// "Alien 3" in the folder of "Alien" is not "Alien".
    /// </summary>
    public static bool FitsFolder(string fileKey, string folderKey)
    {
        if (fileKey == folderKey)
        {
            return true;
        }

        var file = fileKey.Split(' ');
        var folder = folderKey.Split(' ');
        return file.All(folder.Contains) || (file.Length == folder.Length + 1 && file.Skip(1).SequenceEqual(folder));
    }

    public static bool IsGeneric(string? key) => key is null || GenericName.IsMatch(key);

    /// <summary>"Matrix, The" is how sorted folders write "The Matrix".</summary>
    private static string MoveArticleToTheFront(string title)
    {
        var comma = title.LastIndexOf(',');
        if (comma <= 0)
        {
            return title;
        }

        var tail = title[(comma + 1)..].Trim();
        return Articles.Contains(tail.ToLowerInvariant()) ? $"{tail} {title[..comma]}" : title;
    }

    /// <summary>Runs of single letters are initials: "S.W.A.T.", "S W A T" and "SWAT" are one word.</summary>
    private static List<string> JoinInitials(string[] words)
    {
        var joined = new List<string>(words.Length);
        var initials = new StringBuilder();
        foreach (var word in words)
        {
            if (word.Length == 1 && char.IsLetter(word[0]))
            {
                initials.Append(word);
                continue;
            }

            Flush();
            joined.Add(word);
        }

        Flush();
        return joined;

        void Flush()
        {
            if (initials.Length > 0)
            {
                joined.Add(initials.ToString());
                initials.Clear();
            }
        }
    }
}
