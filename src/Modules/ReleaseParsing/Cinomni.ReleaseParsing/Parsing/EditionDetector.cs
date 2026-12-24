using System.Text.RegularExpressions;

namespace Cinomni.ReleaseParsing.Parsing;

/// <summary>Detects a movie edition (Director's Cut, Extended, IMAX, …) from the tag portion.</summary>
internal static class EditionDetector
{
    private static readonly Regex Edition = ParserRegex.Compile(
        @"\b(director['\u2019]?s?[. _]?cut|final[. _]?cut|extended([. _]?(cut|edition))?|special[. _]?edition"
        + @"|ultimate[. _]?edition|anniversary[. _]?edition|collector['\u2019]?s[. _]?edition|unrated|uncut|imax"
        + @"|remastered|criterion|theatrical([. _]?cut)?|redux)\b");

    public static string? Detect(string scope)
    {
        var match = Edition.Match(scope);
        if (!match.Success)
        {
            return null;
        }

        var words = match.Value
            .Replace('.', ' ')
            .Replace('_', ' ')
            // A release name has no apostrophes and a file somebody named by hand does; it is one edition.
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\u2019", string.Empty, StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());

        return string.Join(' ', words);
    }
}
