using System.Globalization;
using System.Text.RegularExpressions;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.ReleaseParsing.Contracts;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="TitleFolder">
/// The folder that stands for the title, relative to the root: where a series keeps its .nfo.
/// </param>
public sealed record LibraryPathReading(LibraryNameReading Name, string? TitleFolder);

/// <summary>
/// Reads what a file in somebody's own library says it is, from its name and the folders it is in.
/// <para>
/// The words, the year and the numbering come from the platform's one release vocabulary
/// (<see cref="IReleaseParser"/>, <see cref="EpisodeFileParser"/>). What is added here is what only a
/// library has: a folder per title, a folder per season with bare numbers in it, provider ids in
/// brackets, and names that say one thing while their folder says another. Pure: it never looks at the
/// disk, and it never throws for a hostile name.
/// </para>
/// </summary>
public sealed class LibraryNameReader(
    IReleaseParser releaseParser,
    EpisodeFileParser episodeParser,
    ReleaseQualityReader qualityReader,
    TimeProvider clock)
{
    /// <summary>Longest name handed to a regular expression. A longer one is not a title.</summary>
    private const int MaxNameLength = 500;

    /// <summary>
    /// Put inside a name to stop the release parser reading a number as an episode, and taken out of
    /// whatever it returns. It is a character no title holds and no pattern treats as a separator.
    /// </summary>
    private const char NotANumber = '\u2060';

    private static readonly Regex IdTag = Compile(
        @"[\[{(]\s*(tmdb|themoviedb|tvdb|thetvdb|imdb|tvmaze)\s*(?:id)?\s*[-=: ]\s*(tt\d{5,12}|\d{1,12})\s*[\]})]");

    private static readonly Regex BareImdbTag = Compile(@"[\[{(]\s*(tt\d{5,12})\s*[\]})]");

    private static readonly Regex EditionTag = Compile(@"\{edition-([^{}]{1,100})\}");

    private static readonly Regex YearInBrackets = Compile(@"[(\[](?:19|20)\d{2}[)\]]");

    /// <summary>1x02-03 and 1x02-1x03, which become the S01E02-E03 the parser reads as a range.</summary>
    private static readonly Regex CrossRange = Compile(
        @"(?<![a-z0-9])(\d{1,3})x(\d{1,4})(?:[ ._]*-[ ._]*(\d{1,3})x|-)(\d{1,4})(?!\d)");

    /// <summary>S01E01+E02 and S01E01 &amp; E02, which become the S01E01E02 it reads as a list.</summary>
    private static readonly Regex JoinedEpisodes = Compile(@"(?<=S\d{1,3}[. _]?E\d{1,4})[ ._]*[+&][ ._]*E?(?=\d{1,4}(?!\d))");

    /// <summary>S05E01 - 12 Monkeys: a dash between spaces introduces the episode's title, not a range.</summary>
    private static readonly Regex NumberInEpisodeTitle = Compile(
        @"(?<=E(\d{1,4}))([ ._]+-[ ._]+)(\d{1,4})(?!\d)(?<end>$|[ ._]+-)?");

    /// <summary>The numbers of a film's own title that look like a season or an absolute episode.</summary>
    private static readonly Regex NumberOfATitle = Compile(
        @"(?<=(?:season|series)[. _-]?|(?<![a-z0-9])s|[. _]-[. _])(?=\d{1,4}(?!\d))");

    private static readonly Regex NamedEpisode = Compile(
        @"(?:^|[ ._-])(?:e|ep|eps|episode|episodio|cap|capitulo|folge)[ ._-]?(\d{1,3})(?:[ ._]?-[ ._]?(?:e|ep)?(\d{1,3}))?(?![\da-z])");

    private static readonly Regex LeadingEpisode = Compile(@"^(\d{1,3})(?:-(\d{1,3}))?(?![\da-z])");

    private static readonly Regex DiscPiece = Compile(@"[ ._-](?:cd|dvd|disc|disk)[ ._-]?[1-9]$");

    private static readonly Regex PartPiece = Compile(@"(?:19|20)\d{2}.*[ ._-](?:part|pt)[ ._-]?[1-9]$");

    /// <summary>Most episodes one file is believed to hold when only bare numbers say so.</summary>
    private const int MaxBareRange = 10;

    public LibraryPathReading Read(string relativePath)
    {
        try
        {
            return ReadCore(relativePath);
        }
        catch (RegexMatchTimeoutException)
        {
            // A name built to be slow to read says nothing, exactly like one that is only punctuation.
            return new LibraryPathReading(
                new LibraryNameReading(LibraryFileKind.Movie, null, null, null, null, [], [], null, null, null, []), null);
        }
    }

    private LibraryPathReading ReadCore(string relativePath)
    {
        var segments = relativePath.Split('/');
        var file = Strip(Path.GetFileNameWithoutExtension(segments[^1]));
        // Nearest folder first, each with the path it has below the root.
        var folders = Enumerable.Range(1, segments.Length - 1)
            .Select(depth => (Tagged: Strip(segments[^(depth + 1)]), Path: string.Join('/', segments[..^depth])))
            .ToList();

        var seasonAt = folders.FindIndex(folder => SeasonOf(folder.Tagged.Text) is not null);
        int? folderSeason = seasonAt < 0 ? null : SeasonOf(folders[seasonAt].Tagged.Text);

        var numbered = PrepareNumbering(file.Text);
        var numbering = episodeParser.Read(numbered, folderSeason);
        // The part of the name that can hold a title: all of it, or what comes before a bare number.
        var titled = numbered;
        if (!HasUnits(numbering) && folderSeason is { } season)
        {
            var seriesKey = seasonAt + 1 < folders.Count ? Parse(folders[seasonAt + 1].Tagged.Text).Key : null;
            if (BareEpisode(file.Text, season, seriesKey) is { } bare)
            {
                (numbering, titled) = (bare.Numbering, file.Text[..bare.At]);
            }
        }

        // A folder per episode, as releases are unpacked: the folder carries the numbering its file lost.
        var numberedByFolder = false;
        if (!HasUnits(numbering) && folderSeason is null && folders.Count > 0
            && episodeParser.Read(PrepareNumbering(folders[0].Tagged.Text), null) is { EpisodeNumbers.Count: > 0 } ofFolder)
        {
            numbering = ofFolder;
            numberedByFolder = true;
        }

        var isSeries = folderSeason is not null
            || numbering is { EpisodeNumbers.Count: > 0 } or { AirDate: not null }
            // "Name - 05" is an episode; "Name - 05 - Title (1980)" is the fifth film of something.
            || (numbering is { AbsoluteNumbers.Count: > 0 } && !YearInBrackets.IsMatch(file.Text));

        var parent = folders.Count == 0 ? null : folders[0].Tagged.Text;
        var quality = qualityReader.Read(file.Text + ".x", parent);
        return isSeries
            ? ReadSeries(file, titled, folders, seasonAt, HasUnits(numbering) ? numbering : null, numberedByFolder, quality)
            : ReadFilm(file, folders, quality);
    }

    // -- films ------------------------------------------------------------------------------------

    private LibraryPathReading ReadFilm(TaggedName file, List<(TaggedName Tagged, string Path)> folders, ReleaseQualityInfo? quality)
    {
        var own = Parse(NumberOfATitle.Replace(file.Text, NotANumber.ToString()));

        // The film's own folder is one that carries a year or an id. Any other is a shelf: "Action", "HD".
        var near = folders.Take(2)
            .Select(folder => (folder.Tagged, folder.Path, Name: Parse(NumberOfATitle.Replace(folder.Tagged.Text, NotANumber.ToString()))))
            .ToList();
        var home = near.FirstOrDefault(folder => folder.Tagged.Ids.Count > 0 || folder.Name.Year is not null);

        var name = own;
        var disagree = false;
        if (home.Path is null)
        {
            if (LibraryTitles.IsGeneric(own.Key) && own.Year is null)
            {
                // "movie.mkv", "Films/movie.mkv" and "Disc 2/video.mkv" have no title anywhere; "300/movie.mkv"
                // does, and "300.mkv" too.
                var nearest = near.Count > 0 ? near[0].Name : own;
                name = nearest.Key is { } key && LibraryTitles.IsGeneric(key) && !key.All(char.IsAsciiDigit)
                    ? NameParts.None
                    : nearest;
            }
        }
        else if (LibraryTitles.IsGeneric(own.Key) && own.Year is null)
        {
            name = home.Name;
        }
        else
        {
            var fits = home.Name.Key is null || own.Key is null || LibraryTitles.FitsFolder(own.Key, home.Name.Key);
            var yearsDiffer = own.Year is not null && home.Name.Year is not null && own.Year != home.Name.Year;
            // A folder with an id is allowed to hold a file with a meaningless name, but not one that
            // names a different year: that one was put there by mistake.
            disagree = yearsDiffer || (!fits && (own.Year is not null || home.Tagged.Ids.Count == 0));
            name = own.Year is null && home.Name.Key is not null ? home.Name : own;
        }

        var isPart = DiscPiece.IsMatch(file.Text) || PartPiece.IsMatch(file.Text);
        return new LibraryPathReading(
            new LibraryNameReading(
                LibraryFileKind.Movie,
                name.Title,
                name.Key,
                name.Year ?? own.Year,
                Season: null,
                Episodes: [],
                Absolutes: [],
                AirDate: null,
                file.Edition ?? own.Edition ?? home.Tagged?.Edition ?? (home.Path is null ? null : home.Name.Edition),
                quality,
                [.. file.Ids, .. home.Tagged?.Ids ?? []],
                disagree,
                isPart),
            home.Path);
    }

    // -- series -----------------------------------------------------------------------------------

    private LibraryPathReading ReadSeries(
        TaggedName file,
        string titled,
        List<(TaggedName Tagged, string Path)> folders,
        int seasonAt,
        EpisodeFileNumbering? numbering,
        bool numberedByFolder,
        ReleaseQualityInfo? quality)
    {
        // The title before the numbering. A file that is only a number, or numbered by its folder, has none.
        var own = numbering is null || numberedByFolder || titled.Length == 0 ? NameParts.None : Parse(titled, titleOnly: true);

        // The folder above the season folder is the series. Without one it is the folder the file is in,
        // unless that is a season pack inside the folder of the series.
        var homeAt = seasonAt + 1;
        if (seasonAt < 0 && folders.Count > 1 && Parse(folders[0].Tagged.Text) is { IsSeasonPack: true, Key: { } packKey }
            && Parse(folders[1].Tagged.Text).Key is { } above && LibraryTitles.FitsFolder(packKey, above))
        {
            homeAt = 1;
        }

        var hasHome = homeAt < folders.Count;
        var home = hasHome ? Parse(folders[homeAt].Tagged.Text) : NameParts.None;
        var ids = hasHome && folders[homeAt].Tagged.Ids.Count > 0 ? folders[homeAt].Tagged.Ids : file.Ids;
        // Certainly the series' own folder, rather than a shelf like "TV".
        var isHome = hasHome && (seasonAt >= 0 || home.Year is not null || folders[homeAt].Tagged.Ids.Count > 0 || home.IsSeasonPack);

        var name = own;
        var disagree = false;
        if (home.Key is not null)
        {
            if (own.Key is null)
            {
                name = home;
            }
            else
            {
                var fits = LibraryTitles.FitsFolder(own.Key, home.Key);
                var yearsDiffer = own.Year is not null && home.Year is not null && own.Year != home.Year;
                disagree = isHome && (!fits || yearsDiffer) && (yearsDiffer || folders[homeAt].Tagged.Ids.Count == 0);
                name = isHome || fits ? home : own;
            }
        }

        return new LibraryPathReading(
            new LibraryNameReading(
                LibraryFileKind.Series,
                name.Title,
                name.Key,
                name.Year ?? (name.Key == own.Key || home.Key is null ? own.Year : home.Year),
                numbering?.SeasonNumber,
                numbering?.EpisodeNumbers ?? [],
                numbering?.AbsoluteNumbers ?? [],
                numbering?.AirDate,
                file.Edition,
                quality,
                ids,
                disagree),
            hasHome && (isHome || name.Key == home.Key) ? folders[homeAt].Path : null);
    }

    /// <summary>
    /// The number of a file inside a season folder that says nothing but the number: "05", "05 - Title",
    /// "Episode 5". Not a number the series itself starts with ("24", "30 Rock").
    /// </summary>
    private static (EpisodeFileNumbering Numbering, int At)? BareEpisode(string name, int season, string? seriesKey)
    {
        var match = NamedEpisode.Match(name);
        if (!match.Success)
        {
            match = LeadingEpisode.Match(name);
            if (!match.Success || (seriesKey is not null && seriesKey.Split(' ')[0] == match.Groups[1].Value))
            {
                return null;
            }
        }

        var from = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var to = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : from;
        if (to < from || to - from > MaxBareRange)
        {
            to = from;
        }

        return (new EpisodeFileNumbering(season, [.. Enumerable.Range(from, to - from + 1)], [], null), match.Index);
    }

    private static bool HasUnits(EpisodeFileNumbering? numbering) =>
        numbering is { SeasonNumber: not null, EpisodeNumbers.Count: > 0 } or { AbsoluteNumbers.Count: > 0 } or { AirDate: not null };

    /// <summary>Rewrites the numberings the shared parser would misread into ones it reads right.</summary>
    private static string PrepareNumbering(string name)
    {
        var text = CrossRange.Replace(name, match =>
        {
            var from = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var to = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
            var sameSeason = !match.Groups[3].Success || match.Groups[3].Value.TrimStart('0') == match.Groups[1].Value.TrimStart('0');
            return sameSeason && to > from && to - from <= MaxBareRange
                ? $"S{match.Groups[1].Value}E{match.Groups[2].Value}-E{match.Groups[4].Value}"
                : match.Value;
        });
        text = JoinedEpisodes.Replace(text, "E");
        return NumberInEpisodeTitle.Replace(text, match =>
        {
            var episode = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var number = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            return number == episode + 1 && match.Groups["end"].Success
                ? match.Value
                : $"{match.Groups[2].Value}{NotANumber}{match.Groups[3].Value}{match.Groups["end"].Value}";
        });
    }

    /// <summary>The season a folder stands for, also when it says more than that ("Season 1 (1994)").</summary>
    private static int? SeasonOf(string folder)
    {
        if (EpisodeFileParser.SeasonOfFolder(folder.Trim()) is { } whole)
        {
            return whole;
        }

        var words = folder.Split([' ', '.', '_'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 2 && words[1].All(char.IsAsciiDigit)
            ? EpisodeFileParser.SeasonOfFolder($"{words[0]} {words[1]}")
            : null;
    }

    // -- names ------------------------------------------------------------------------------------

    private sealed record NameParts(string? Title, string? Key, int? Year, string? Edition, bool IsSeasonPack)
    {
        public static readonly NameParts None = new(null, null, null, null, false);
    }

    private NameParts Parse(string text, bool titleOnly = false)
    {
        var parsed = releaseParser.Parse(text);
        if (parsed.IsFailure)
        {
            return NameParts.None;
        }

        var title = parsed.Value.Title?.Replace(NotANumber.ToString(), string.Empty, StringComparison.Ordinal);
        var year = parsed.Value.Year;
        if (year > clock.GetUtcNow().Year + 1)
        {
            // "Blade Runner 2049": nothing was released then, so it is a word of the title.
            title = $"{title} {year}";
            year = null;
        }

        var numbering = parsed.Value.Numbering;
        return new NameParts(
            title,
            LibraryTitles.KeyOf(title),
            year,
            titleOnly ? null : parsed.Value.Edition,
            numbering is { Season: not null, Episodes.Count: 0 });
    }

    /// <summary>A name without the tags in it, and what the tags said.</summary>
    private sealed record TaggedName(string Text, IReadOnlyList<LibraryExternalId> Ids, string? Edition);

    private static TaggedName Strip(string name)
    {
        // Half of a character, which a cut in the wrong place leaves behind, cannot be compared or stored.
        var text = string.Concat((name.Length > MaxNameLength ? name[..MaxNameLength] : name).EnumerateRunes());
        var ids = new List<LibraryExternalId>();
        text = IdTag.Replace(text, match =>
        {
            var provider = match.Groups[1].Value.ToLowerInvariant() switch
            {
                "tmdb" or "themoviedb" => "tmdb",
                "tvdb" or "thetvdb" => "tvdb",
                var other => other,
            };
            var value = match.Groups[2].Value.ToLowerInvariant();
            // Only IMDb writes its numbers with letters in front; anything else is a mistyped tag.
            if (value.StartsWith("tt", StringComparison.Ordinal) == (provider == "imdb"))
            {
                ids.Add(new LibraryExternalId(provider, value));
            }

            return " ";
        });
        text = BareImdbTag.Replace(text, match =>
        {
            ids.Add(new LibraryExternalId("imdb", match.Groups[1].Value.ToLowerInvariant()));
            return " ";
        });

        string? edition = null;
        text = EditionTag.Replace(text, match =>
        {
            edition ??= match.Groups[1].Value.Trim();
            return " ";
        });
        return new TaggedName(text.Trim(), ids, edition);
    }

    private static Regex Compile(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
}
