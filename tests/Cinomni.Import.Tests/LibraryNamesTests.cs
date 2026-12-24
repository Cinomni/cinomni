using System.Text;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;

namespace Cinomni.Import.Tests;

/// <summary>
/// The three small readings a library folder rests on: when two titles are the same, which names are not
/// media to keep, and the ids an information file gives.
/// </summary>
public sealed class LibraryNamesTests
{
    [Theory]
    [InlineData("The Quiet Harbour", "quiet harbour, the")]
    [InlineData("L'Été", "Lete")]
    [InlineData("Salt & Iron", "Salt and Iron")]
    [InlineData("S.W.A.T.", "SWAT")]
    [InlineData("Straße", "strasse")]
    [InlineData("Harbour: The Return", "harbour the return")]
    public void Two_spellings_of_a_title_have_one_key(string one, string other) =>
        Assert.Equal(LibraryTitles.KeyOf(one), LibraryTitles.KeyOf(other));

    [Theory]
    [InlineData("Harbour", "Harbour 2")]
    [InlineData("Harbour", "The Harbour")]
    [InlineData("Harbour", "Harbours")]
    public void Titles_that_are_only_alike_do_not(string one, string other) =>
        Assert.NotEqual(LibraryTitles.KeyOf(one), LibraryTitles.KeyOf(other));

    [Theory]
    [InlineData("movie", true)]
    [InlineData("title00", true)]
    [InlineData("vts 01 1", true)]
    [InlineData("disc 2", true)]
    [InlineData("harbour", false)]
    [InlineData("movie night", false)]
    public void A_name_every_ripper_gives_says_nothing(string key, bool isGeneric) =>
        Assert.Equal(isGeneric, LibraryTitles.IsGeneric(key));

    [Theory]
    [InlineData("Extras", LibrarySkipReason.ExtraFolder)]
    [InlineData("behind-the-scenes", LibrarySkipReason.ExtraFolder)]
    [InlineData(".recycle", LibrarySkipReason.ReservedFolder)]
    [InlineData(".git", LibrarySkipReason.Hidden)]
    [InlineData("@eaDir", LibrarySkipReason.SystemFolder)]
    [InlineData("lost+found", LibrarySkipReason.SystemFolder)]
    // Titles that hold one of the words.
    [InlineData("The Interview (2014)", null)]
    [InlineData("Trailer Park Boys", null)]
    [InlineData("Extras (2005)", null)]
    public void Only_a_folder_whose_whole_name_says_extras_is_one(string folder, LibrarySkipReason? skip) =>
        Assert.Equal(skip, new LibraryFolderFilter(new ImportOptions()).SkipFolder(folder));

    [Theory]
    [InlineData("film.mkv", null)]
    [InlineData("Sample Size (2010).mkv", LibrarySkipReason.ExtraFile)]
    [InlineData("Free Sample People (2010).mkv", null)]
    [InlineData("film-sample.mkv", LibrarySkipReason.ExtraFile)]
    [InlineData("film-trailer.mp4", LibrarySkipReason.ExtraFile)]
    [InlineData("film.mkv.part", LibrarySkipReason.PartialDownload)]
    [InlineData("film.mkv.!qB", LibrarySkipReason.PartialDownload)]
    [InlineData(".film.mkv", LibrarySkipReason.Hidden)]
    [InlineData("film.srt", LibrarySkipReason.NotVideo)]
    [InlineData("film", LibrarySkipReason.NotVideo)]
    public void What_is_not_a_film_or_an_episode_is_left_out(string file, LibrarySkipReason? skip) =>
        Assert.Equal(skip, new LibraryFolderFilter(new ImportOptions()).SkipFile(file));

    // -- information files ------------------------------------------------------------------------

    [Theory]
    [InlineData("<movie><uniqueid type=\"tmdb\">603</uniqueid><uniqueid type=\"imdb\">tt0133093</uniqueid></movie>", "tmdb:603 imdb:tt0133093")]
    [InlineData("<movie><tmdbid>603</tmdbid></movie>", "tmdb:603")]
    [InlineData("<movie><id>tt0133093</id></movie>", "imdb:tt0133093")]
    // A bare number does not say whose it is, and an actor's id is not the film's.
    [InlineData("<movie><id>603</id></movie>", "")]
    [InlineData("<movie><actor><tmdbid>6384</tmdbid></actor><title>x</title></movie>", "")]
    // Two numbers of one provider: neither is believed.
    [InlineData("<movie><tmdbid>603</tmdbid><uniqueid type=\"tmdb\">604</uniqueid></movie>", "")]
    // Not a film.
    [InlineData("<episodedetails><uniqueid type=\"tmdb\">603</uniqueid></episodedetails>", "")]
    [InlineData("<tvshow><uniqueid type=\"tmdb\">603</uniqueid></tvshow>", "")]
    // Plain text with the address of its page.
    [InlineData("see https://www.themoviedb.org/movie/603-title for more", "tmdb:603")]
    [InlineData("https://www.themoviedb.org/tv/1399", "")]
    [InlineData("", "")]
    public void The_ids_of_a_film_are_read_from_its_information_file(string content, string expected) =>
        Assert.Equal(expected, Ids(content, LibraryFileKind.Movie));

    [Fact]
    public void A_series_has_an_information_file_of_its_own_kind()
    {
        Assert.Equal("tvdb:81189", Ids("<tvshow><uniqueid type=\"tvdb\">81189</uniqueid></tvshow>", LibraryFileKind.Series));
        Assert.Equal(string.Empty, Ids("<movie><tmdbid>603</tmdbid></movie>", LibraryFileKind.Series));
    }

    [Fact]
    public void An_information_file_cannot_reach_outside_itself_or_grow()
    {
        var target = Path.GetTempFileName();
        try
        {
            File.WriteAllText(target, "603");
            var external = $"<!DOCTYPE movie [<!ENTITY x SYSTEM \"file://{target}\">]><movie><tmdbid>&x;</tmdbid></movie>";
            Assert.Equal(string.Empty, Ids(external, LibraryFileKind.Movie));
        }
        finally
        {
            File.Delete(target);
        }

        const string Growing = "<!DOCTYPE movie [<!ENTITY a \"1111111111\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]><movie><tmdbid>&b;</tmdbid></movie>";
        Assert.Equal(string.Empty, Ids(Growing, LibraryFileKind.Movie));
        Assert.Equal(string.Empty, Ids("<movie><tmdbid>603", LibraryFileKind.Movie));
        Assert.Equal(string.Empty, Ids(string.Concat(Enumerable.Repeat("<movie>", 20_000)), LibraryFileKind.Movie));
        Assert.Empty(LibraryNfo.ReadIds([0xFF, 0xFE, 0x00, 0xD8, 0x3C], LibraryFileKind.Movie));
    }

    private static string Ids(string content, LibraryFileKind kind) =>
        string.Join(' ', LibraryNfo.ReadIds(Encoding.UTF8.GetBytes(content), kind).Select(id => $"{id.Provider}:{id.Value}"));
}
