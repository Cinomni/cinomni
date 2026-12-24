using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.ReleaseParsing.Parsing;

namespace Cinomni.Import.Tests;

/// <summary>
/// What a file of somebody's own library says it is by its name and folders. The real parsers are used:
/// what is proved here is how a name, its folder and its season folder are put together.
/// </summary>
public sealed class LibraryNameReaderTests
{
    private static readonly ReleaseParser Releases = new();

    private readonly LibraryNameReader _reader =
        new(Releases, new EpisodeFileParser(new EpisodeNumberParser()), new ReleaseQualityReader(Releases), new Now());

    [Theory]
    [InlineData("Inland Sea (1999).mkv", "inland sea", 1999)]
    [InlineData("inland.sea.1999.1080p.BluRay.x264-GRP.mkv", "inland sea", 1999)]
    [InlineData("Inland Sea (1999)/film.mkv", "inland sea", 1999)]
    [InlineData("Inland Sea (1999)/inland.sea.mkv", "inland sea", 1999)]
    [InlineData("Drama/Inland Sea (1999)/film.mkv", "inland sea", 1999)]
    [InlineData("Sea, The (1999).mkv", "the sea", 1999)]
    // A number that belongs to the title is not a year, a season or an episode.
    [InlineData("Blade Runner 2049 (2017).mkv", "blade runner 2049", 2017)]
    [InlineData("Blade Runner 2049.mkv", "blade runner 2049", null)]
    [InlineData("1917 (2019).mkv", "1917", 2019)]
    [InlineData("300/movie.mkv", "300", null)]
    [InlineData("300.mkv", "300", null)]
    [InlineData("Season 5 (2010).mkv", "season 5", 2010)]
    [InlineData("Harbour - 05 - The Storm (1980).mkv", "harbour 05 the storm", 1980)]
    // A shelf is not a title, and nothing at all is not one either.
    [InlineData("movie.mkv", null, null)]
    [InlineData("Films/movie.mkv", null, null)]
    [InlineData("Disc 2/video.mkv", null, null)]
    [InlineData("----.mkv", null, null)]
    public void A_film_is_read_from_its_name_or_the_folder_that_stands_for_it(string path, string? key, int? year)
    {
        var name = _reader.Read(path).Name;

        Assert.Equal((LibraryFileKind.Movie, key, year, false), (name.Kind, name.TitleKey, name.Year, name.NamesDisagree));
    }

    [Theory]
    [InlineData("Dockside/Season 02/Dockside - S02E05 - The Tide.mkv", "dockside", 2, "5")]
    [InlineData("Dockside/Season 2/05.mkv", "dockside", 2, "5")]
    [InlineData("Dockside/Season 2/05 - The Tide.mkv", "dockside", 2, "5")]
    [InlineData("Dockside/Temporada 2/Episodio 5.mkv", "dockside", 2, "5")]
    [InlineData("Dockside/S02/s02e05.mkv", "dockside", 2, "5")]
    [InlineData("Dockside.S02E05.720p.HDTV.x264-GRP.mkv", "dockside", 2, "5")]
    [InlineData("TV/Dockside 2x05.mkv", "dockside", 2, "5")]
    [InlineData("Dockside/Specials/Dockside - 02.mkv", "dockside", 0, "2")]
    [InlineData("Dockside/Season 0/S00E02.mkv", "dockside", 0, "2")]
    // Several episodes in one file, in the ways people write it.
    [InlineData("Dockside/Season 2/Dockside S02E05-E07.mkv", "dockside", 2, "5 6 7")]
    [InlineData("Dockside/Season 2/Dockside S02E05E06.mkv", "dockside", 2, "5 6")]
    [InlineData("Dockside/Season 2/Dockside S02E05+E06.mkv", "dockside", 2, "5 6")]
    [InlineData("Dockside/Season 2/2x05-06.mkv", "dockside", 2, "5 6")]
    [InlineData("Dockside/Season 2/2x05-2x06.mkv", "dockside", 2, "5 6")]
    // A number that opens the episode's title is not the end of a range.
    [InlineData("Dockside/Season 2/Dockside - S02E05 - 12 Boats.mkv", "dockside", 2, "5")]
    // The folder of one release, whose file lost its numbering.
    [InlineData("Dockside.S02E05.1080p.WEB-DL.x264-GRP/grp-abc.mkv", "dockside", 2, "5")]
    // The name of the series is a number too.
    [InlineData("24/Season 2/24 S02E05.mkv", "24", 2, "5")]
    public void An_episode_is_read_from_its_name_and_the_folders_above_it(string path, string key, int season, string episodes)
    {
        var name = _reader.Read(path).Name;

        Assert.Equal((LibraryFileKind.Series, key, season, false), (name.Kind, name.TitleKey, name.Season, name.NamesDisagree));
        Assert.Equal(episodes, string.Join(' ', name.Episodes));
    }

    [Fact]
    public void A_number_of_the_series_itself_is_not_an_episode_of_it()
    {
        var name = _reader.Read("24/Season 2/24.mkv").Name;

        Assert.Equal(LibraryFileKind.Series, name.Kind);
        Assert.Empty(name.Episodes);
    }

    [Fact]
    public void Numbering_without_seasons_and_by_date_is_kept_as_what_it_is()
    {
        var absolute = _reader.Read("Dockside/[Group] Dockside - 123 (1080p).mkv").Name;
        Assert.Equal((LibraryFileKind.Series, null), (absolute.Kind, absolute.Season));
        Assert.Equal([123], absolute.Absolutes);

        var daily = _reader.Read("Dockside/Dockside.2024.03.01.1080p.WEB.mkv").Name;
        Assert.Equal((LibraryFileKind.Series, new DateOnly(2024, 3, 1)), (daily.Kind, daily.AirDate));
    }

    [Theory]
    [InlineData("Whatever {tmdb-603}.mkv", "tmdb:603")]
    [InlineData("Whatever [tmdbid=603].mkv", "tmdb:603")]
    [InlineData("Whatever [imdbid-tt0133093]/film.mkv", "imdb:tt0133093")]
    [InlineData("Whatever (tt0133093).mkv", "imdb:tt0133093")]
    [InlineData("Whatever [tvdbid-81189]/Season 1/S01E01.mkv", "tvdb:81189")]
    [InlineData("Whatever {tmdb-603} {imdb-tt0133093}.mkv", "tmdb:603 imdb:tt0133093")]
    // Not ids: a number without its provider, and one written for the wrong provider.
    [InlineData("Whatever [603].mkv", "")]
    [InlineData("Whatever {imdb-603}.mkv", "")]
    [InlineData("Whatever {tmdb-tt0133093}.mkv", "")]
    public void Ids_in_brackets_are_read_and_are_no_part_of_the_title(string path, string ids)
    {
        var name = _reader.Read(path).Name;

        Assert.Equal(ids, string.Join(' ', name.Ids.Select(id => $"{id.Provider}:{id.Value}")));
        if (ids.Length > 0)
        {
            Assert.Contains(name.TitleKey, new[] { "whatever", "film" });
        }
    }

    [Theory]
    // The year, or the title, of the folder and the file are of two different films.
    [InlineData("Inland Sea (1999)/Inland Sea (2004).mkv", true)]
    [InlineData("Inland Sea (1999)/Copper Sky (1999).mkv", true)]
    [InlineData("Dockside/Season 1/Far Meadow S01E01.mkv", true)]
    [InlineData("Dockside/Season 1/Far Meadow - Episode 1.mkv", true)]
    [InlineData("Dockside/Season 1/Dockside - Episode 1.mkv", false)]
    // Shorter, or with the name of a group in front, is the same title.
    [InlineData("Inland Sea The Return (1999)/inland.sea.mkv", false)]
    [InlineData("Inland Sea (1999)/grp-inland.sea.mkv", false)]
    // An id settles what the folder holds, but not a file that names another year.
    [InlineData("Inland Sea (1999) {tmdb-1}/abc123.mkv", false)]
    [InlineData("Inland Sea (1999) {tmdb-1}/Inland Sea (2004).mkv", true)]
    public void A_file_and_its_folder_have_to_name_the_same_title(string path, bool disagree) =>
        Assert.Equal(disagree, _reader.Read(path).Name.NamesDisagree);

    [Theory]
    [InlineData("Inland Sea (1999)/Inland Sea (1999) CD1.avi", true)]
    [InlineData("Inland Sea (1999)/Inland Sea (1999) - part2.avi", true)]
    [InlineData("Inland Sea Part 2 (1999).mkv", false)]
    public void One_piece_of_a_film_is_told_from_a_sequel(string path, bool isPart) =>
        Assert.Equal(isPart, _reader.Read(path).Name.IsPart);

    [Fact]
    public void The_edition_is_read_from_a_tag_the_name_or_the_folder()
    {
        Assert.Equal("Final Cut", _reader.Read("Inland Sea (1999) {edition-Final Cut}.mkv").Name.Edition);
        Assert.NotNull(_reader.Read("Inland Sea (1999)/Inland Sea (1999) Director's Cut.mkv").Name.Edition);
        Assert.NotNull(_reader.Read("Inland Sea (1999) Extended/Inland Sea (1999).mkv").Name.Edition);
        Assert.Null(_reader.Read("Inland Sea (1999).mkv").Name.Edition);
    }

    [Fact]
    public void The_folder_that_stands_for_the_title_is_where_its_information_file_would_be()
    {
        Assert.Equal("TV/Dockside", _reader.Read("TV/Dockside/Season 1/S01E01.mkv").TitleFolder);
        Assert.Equal("Films/Inland Sea (1999)", _reader.Read("Films/Inland Sea (1999)/film.mkv").TitleFolder);
        Assert.Null(_reader.Read("Films/Inland Sea (1999).mkv").TitleFolder);
    }

    [Fact]
    public void No_name_is_slow_enough_or_strange_enough_to_stop_it()
    {
        string[] names =
        [
            "/",
            ".mkv",
            new string('(', 5000) + ".mkv",
            string.Concat(Enumerable.Repeat("S01E", 2000)) + ".mkv",
            string.Concat(Enumerable.Repeat("1x2-", 2000)) + ".mkv",
            string.Concat(Enumerable.Repeat("[tmdb-", 2000)) + ".mkv",
            "a/b\nc/\u202Egnp.exe\u0007.mkv",
            "Season 999999999999/99999999999999.mkv",
            "S01E99999999999999999999.mkv",
            "\uD800.mkv",
        ];

        Assert.All(names, name => Assert.NotNull(_reader.Read(name).Name));
    }

    private sealed class Now : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
