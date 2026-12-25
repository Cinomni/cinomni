using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>What a file of the corpus has to end up as.</summary>
/// <param name="Path">Below the folder.</param>
/// <param name="Title">The provider's id of its title, or null when nobody can tell from the name.</param>
/// <param name="Episodes">How many episodes it holds; zero for a film.</param>
/// <param name="Copy">What kind of copy it is, when it is not the first of its title.</param>
/// <param name="Reason">Why it waits for a person, when it does.</param>
internal sealed record CorpusFile(string Path, string? Title, int Episodes = 0, LibraryDuplicateKind? Copy = null, string? Reason = null)
{
    public bool IsRegistered => Copy is null && Reason is null;
}

/// <summary>
/// A library of a thousand files as somebody might really have it: six hundred films named in eight ways,
/// ten series, files with two episodes, other editions, plain copies, and names that do not say enough. It
/// is made from word lists and counters, so it is the same one every time and nothing in it exists.
/// </summary>
internal static class Corpus
{
    private static readonly string[] First =
    [
        "Amber", "Broken", "Copper", "Distant", "Eastern", "Fallen", "Golden", "Hidden", "Iron", "Jade", "Late", "Marble",
        "Northern", "Open", "Paper", "Quiet", "Rising", "Silver", "The Long", "Under", "Velvet", "Winter", "The Yellow", "Second", "L'Été",
    ];

    private static readonly string[] Last =
    [
        "Harbour", "Harbour Lights", "Bridge", "Orchard", "Station", "River", "River Crossing", "Letters", "Garden", "Lantern",
        "Summer", "Mountain", "Window", "Voyage", "Signal", "Carnival", "Mirror", "Forest", "Tide", "Hours", "Kingdom", "Road",
        "Road Home", "Shadow", "Season",
    ];

    private static readonly string[] Shows =
    [
        "The Bell Tower", "Cold Ground", "Dockside", "Evening Shift", "Far Meadow", "Glasshouse", "Hill Country", "Inland", "Junction Nine", "Keepers",
    ];

    public const int Films = 600;

    public static IReadOnlyList<CorpusFile> Create(MediaTree tree, LabTitles films, LabTitles shows)
    {
        List<CorpusFile> files =
        [
            .. Enumerable.Range(0, Films).Select(index => Film(tree, films, index)),
            .. Enumerable.Range(0, Shows.Length).SelectMany(index => Episodes(tree, shows, index)),
            .. Enumerable.Range(0, 20).Select(index => Edition(tree, index)),
            .. Enumerable.Range(0, 20).Select(index => Copy(tree, index)),
            .. Enumerable.Range(0, 20).Select(index => Ambiguous(tree, films, shows, index)),
        ];
        AddWhatIsNotMedia(tree);
        return files;
    }

    // -- films ------------------------------------------------------------------------------------

    private static string TitleOf(int film) => $"{First[film % First.Length]} {Last[film / First.Length % Last.Length]}";

    private static int YearOf(int film) => 1950 + (film * 7 % 70);

    private static string IdOf(int film) => $"{10_000 + film}";

    private static CorpusFile Film(MediaTree tree, LabTitles films, int film)
    {
        var (title, year, id) = (TitleOf(film), YearOf(film), IdOf(film));
        films.Add(id, title, year);
        var name = $"{title} ({year})";
        var dots = title.Replace(' ', '.');
        var path = (film % 8) switch
        {
            0 => $"Films/{name}/{name}.mkv",
            1 => $"Films/{dots}.{year}.1080p.BluRay.x264-GRP.mkv",
            2 => $"Films/{name} [1080p].mp4",
            3 => $"Films/{title} [tmdbid-{id}]/film.mkv",
            4 => $"Films/{year / 10 * 10}s/{name}/{dots}.{year}.720p.WEB-DL.H264-GRP.mkv",
            5 => $"Films/{title.Replace(' ', '_')}_({year}).avi",
            6 when title.StartsWith("The ", StringComparison.Ordinal) => $"Films/{title[4..]}, The ({year}).mkv",
            6 => $"Films/{name.ToLowerInvariant()}.mkv",
            _ => $"Films/{film:000}/movie.mkv",
        };
        if (film % 8 == 7)
        {
            tree.Write($"Films/{film:000}/movie.nfo", $"<movie><title>{title}</title><uniqueid type=\"tmdb\" default=\"true\">{id}</uniqueid></movie>");
        }

        tree.Video(path, seconds: 5400 + film);
        return new CorpusFile(path, IdOf(film));
    }

    /// <summary>
    /// Copies and editions are of the films that have a folder of their own, and lie where the scan meets
    /// them after the file they are a copy of: the first file of a title is the one that is proposed.
    /// </summary>
    private static (string Folder, string Name, int Film) Owned(int copy)
    {
        var film = copy * 8;
        var name = $"{TitleOf(film)} ({YearOf(film)})";
        return ($"Films/{name}", name, film);
    }

    private static CorpusFile Edition(MediaTree tree, int index)
    {
        var (folder, name, film) = Owned(index);
        string[] editions = ["Director's Cut", "Extended Edition", "Unrated", "{edition-Restored}"];
        var edition = editions[index % editions.Length];
        var path = $"{folder} {edition}/{name} {edition}.mkv";
        tree.Video(path, seconds: 7000 + film);
        return new CorpusFile(path, IdOf(film), Copy: LibraryDuplicateKind.OtherEdition);
    }

    private static CorpusFile Copy(MediaTree tree, int index)
    {
        var (folder, name, film) = Owned(20 + index);
        var isSame = index % 2 == 0;
        var path = isSame ? $"zz backup/{name}.mkv" : $"zz backup/{name} 720p.mkv";
        if (isSame)
        {
            tree.Video(path, seconds: 5400 + film, content: $"{folder}/{name}.mkv");
        }
        else
        {
            tree.Video(path, seconds: 5400 + film, height: 720);
        }

        return new CorpusFile(path, IdOf(film), Copy: isSame ? LibraryDuplicateKind.SameContent : LibraryDuplicateKind.OtherQuality);
    }

    // -- series -----------------------------------------------------------------------------------

    /// <summary>Two seasons of fifteen episodes in a file each, and four files with two episodes of a third one.</summary>
    private static IEnumerable<CorpusFile> Episodes(MediaTree tree, LabTitles shows, int show)
    {
        var (title, year, id) = (Shows[show], 1980 + (show * 4), $"{70_000 + show}");
        shows.Add(id, title, year, seasons: [15, 15, 8]);
        var dots = title.Replace(' ', '.');
        for (var season = 1; season <= 2; season++)
        {
            for (var episode = 1; episode <= 15; episode++)
            {
                yield return Add(
                    (show % 5) switch
                    {
                        0 => $"Series/{title} ({year})/Season {season:00}/{title} - S{season:00}E{episode:00} - Part {episode}.mkv",
                        1 => $"Series/{title}/Season {season}/{season}x{episode:00}.mkv",
                        2 => $"Series/{dots}.S{season:00}E{episode:00}.720p.HDTV.x264-GRP.mkv",
                        3 => $"Series/{title}/S{season:00}/s{season:00}e{episode:00}.mkv",
                        _ => $"Series/{title} {{tvdb-{id}}}/Season {season}/Episode S{season:00}E{episode:00}.mkv",
                    },
                    episodes: 1);
            }
        }

        for (var pair = 0; pair < 4; pair++)
        {
            var (from, to) = ((pair * 2) + 1, (pair * 2) + 2);
            yield return Add(
                (pair % 4) switch
                {
                    0 => $"Series/{title}/Season 03/{title} - S03E{from:00}-E{to:00}.mkv",
                    1 => $"Series/{title}/Season 03/{dots}.S03E{from:00}E{to:00}.1080p.WEB-DL.mkv",
                    2 => $"Series/{title}/Season 03/{title} 3x{from:00}-3x{to:00}.mkv",
                    _ => $"Series/{title}/Season 03/S03E{from:00}-{to:00}.mkv",
                },
                episodes: 2);
        }

        CorpusFile Add(string path, int episodes)
        {
            tree.Video(path, seconds: 2700 * episodes);
            return new CorpusFile(path, id, episodes);
        }
    }

    // -- names that do not say enough -------------------------------------------------------------

    private static CorpusFile Ambiguous(MediaTree tree, LabTitles films, LabTitles shows, int index)
    {
        var (path, reason) = (index % 5) switch
        {
            0 => ($"Unsorted/Twice Told {(char)('A' + index)}.mkv", LibraryReasons.NoYear),
            1 => ($"Unsorted/Off by Some {(char)('A' + index)} (1999).mkv", LibraryReasons.YearDiffers),
            2 => ($"Unsorted/Home Movie {(char)('A' + index)} (2012).mkv", LibraryReasons.NoCandidate),
            3 => ($"Unsorted/Same Name {(char)('A' + index)}/Season 1/S01E01.mkv", LibraryReasons.SeveralCandidates),
            _ => ($"Unsorted/disc {index}/video.mkv", LibraryReasons.NoTitle),
        };
        switch (index % 5)
        {
            case 0:
                films.Add($"{20_000 + index}", $"Twice Told {(char)('A' + index)}", 1961);
                films.Add($"{20_100 + index}", $"Twice Told {(char)('A' + index)}", 2004);
                break;
            case 1:
                films.Add($"{20_000 + index}", $"Off by Some {(char)('A' + index)}", 2003);
                break;
            case 3:
                shows.Add($"{80_000 + index}", $"Same Name {(char)('A' + index)}", 1988, seasons: [5]);
                shows.Add($"{80_100 + index}", $"Same Name {(char)('A' + index)}", 2018, seasons: [5]);
                break;
        }

        tree.Video(path, seconds: 3000);
        return new CorpusFile(path, Title: null, Reason: reason);
    }

    private static void AddWhatIsNotMedia(MediaTree tree)
    {
        tree.Write("Films/readme.txt", "not a film");
        tree.Video("Films/Extras/interview.mkv");
        tree.Video("Films/sample.mkv");
        tree.Video(".recycle/old (1990).mkv");
    }
}
