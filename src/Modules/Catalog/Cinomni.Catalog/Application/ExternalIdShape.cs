using System.Text.RegularExpressions;
using Cinomni.Catalog.Contracts;

namespace Cinomni.Catalog.Application;

/// <summary>
/// Whether a value has the shape a provider's ids have. Applied to every id a metadata snapshot offers,
/// because that is provider input crossing into Catalog, and a stored id travels on: into Torznab
/// queries, subtitle lookups and the identity check on add. ASCII digits only (<c>\d</c> would accept
/// any Unicode digit) and anchored with <c>\z</c> (<c>$</c> would accept a trailing newline).
/// </summary>
internal static partial class ExternalIdShape
{
    /// <summary>"tt" and seven or more digits; IMDb has used seven and eight, and ten leaves room.</summary>
    [GeneratedRegex(@"\Att[0-9]{7,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImdbPattern();

    /// <summary>A positive integer that fits the column with room to spare: TMDB, TheTVDB and TVMaze ids.</summary>
    [GeneratedRegex(@"\A[1-9][0-9]{0,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumericPattern();

    public static bool IsValid(MetadataProvider provider, string value) => provider switch
    {
        MetadataProvider.Imdb => ImdbPattern().IsMatch(value),
        MetadataProvider.Tmdb or MetadataProvider.Tvdb or MetadataProvider.TvMaze => NumericPattern().IsMatch(value),
        _ => false,
    };
}
