using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Reads the provider ids out of the <c>.nfo</c> some libraries keep beside a title, and nothing else in
/// it. The file is as hostile as any other in the folder: it is read up to a size the caller sets, with
/// no document type and nothing external, and one that is not valid XML is only searched for the address
/// of a title's page, which is what the plain-text ones hold.
/// </summary>
internal static class LibraryNfo
{
    private const int MaxCharacters = 1_000_000;

    private static readonly Regex PageAddress = new(
        @"themoviedb\.org/(?<tmdb>movie|tv)/(?<value>\d{1,12})|imdb\.com/title/(?<imdb>tt\d{5,12})|tvmaze\.com/shows/(?<tvmaze>\d{1,12})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex Number = new(@"^\d{1,12}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex ImdbNumber = new(
        @"^tt\d{5,12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// The ids of the title a document describes. Empty when it describes something else — an episode, a
    /// film where a series is expected — or names one provider twice with different numbers.
    /// </summary>
    public static IReadOnlyList<LibraryExternalId> ReadIds(byte[] content, LibraryFileKind kind)
    {
        List<LibraryExternalId> ids;
        try
        {
            ids = FromXml(content, kind);
        }
        catch (XmlException)
        {
            ids = FromText(content, kind);
        }

        return
        [
            .. ids.Distinct()
                .GroupBy(id => id.Provider)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single()),
        ];
    }

    private static List<LibraryExternalId> FromXml(byte[] content, LibraryFileKind kind)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        using var reader = XmlReader.Create(new MemoryStream(content, writable: false), settings);

        var ids = new List<LibraryExternalId>();
        reader.MoveToContent();
        if (!string.Equals(reader.Name, kind == LibraryFileKind.Series ? "tvshow" : "movie", StringComparison.OrdinalIgnoreCase))
        {
            return ids;
        }

        // Only the document's own fields. The same names appear deeper for actors and for sets, where they
        // number something else.
        reader.Read();
        while (!reader.EOF && reader.Depth > 0)
        {
            if (reader is not { NodeType: XmlNodeType.Element, Depth: 1 })
            {
                reader.Read();
                continue;
            }

            var name = reader.Name.ToLowerInvariant();
            var type = name == "uniqueid" ? reader.GetAttribute("type")?.ToLowerInvariant() : null;
            if (name is "uniqueid" or "id" or "tmdbid" or "imdbid" or "imdb_id" or "tvdbid" or "tvmazeid")
            {
                // Reads the text and steps past the element, which is already the next node.
                Add(ids, type ?? name, ReadText(reader));
            }
            else
            {
                reader.Skip();
            }
        }

        return ids;
    }

    private static string ReadText(XmlReader reader)
    {
        var text = new StringBuilder();
        using (var element = reader.ReadSubtree())
        {
            while (element.Read())
            {
                if (element.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && text.Length < 100)
                {
                    text.Append(element.Value);
                }
            }
        }

        reader.Skip();
        return text.ToString().Trim();
    }

    private static void Add(List<LibraryExternalId> ids, string field, string value)
    {
        var provider = field switch
        {
            "tmdb" or "tmdbid" => "tmdb",
            "tvdb" or "tvdbid" => "tvdb",
            "tvmaze" or "tvmazeid" => "tvmaze",
            "imdb" or "imdbid" or "imdb_id" => "imdb",
            // A bare id has meant different providers over the years; only IMDb's says whose it is.
            "id" => "imdb",
            _ => null,
        };
        if (provider == "imdb" && ImdbNumber.IsMatch(value))
        {
            ids.Add(new LibraryExternalId(provider, value.ToLowerInvariant()));
        }
        else if (provider is not null and not "imdb" && Number.IsMatch(value))
        {
            ids.Add(new LibraryExternalId(provider, value));
        }
    }

    private static List<LibraryExternalId> FromText(byte[] content, LibraryFileKind kind)
    {
        var ids = new List<LibraryExternalId>();
        try
        {
            foreach (Match match in PageAddress.Matches(Encoding.UTF8.GetString(content)))
            {
                if (match.Groups["imdb"].Success)
                {
                    ids.Add(new LibraryExternalId("imdb", match.Groups["imdb"].Value.ToLowerInvariant()));
                }
                else if (match.Groups["tvmaze"].Success && kind == LibraryFileKind.Series)
                {
                    ids.Add(new LibraryExternalId("tvmaze", match.Groups["tvmaze"].Value));
                }
                else if (match.Groups["tmdb"].Success
                    && match.Groups["tmdb"].Value.Equals(kind == LibraryFileKind.Series ? "tv" : "movie", StringComparison.OrdinalIgnoreCase))
                {
                    ids.Add(new LibraryExternalId("tmdb", match.Groups["value"].Value));
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }

        return ids;
    }
}
