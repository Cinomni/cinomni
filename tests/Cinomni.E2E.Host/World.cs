using Cinomni.Discovery.Contracts;
using Cinomni.Metadata.Providers;

namespace Cinomni.E2E.Host;

/// <summary>
/// The scripted world the journeys live in: which titles the metadata provider knows, which releases
/// the indexer offers for them, and which generated media file each release turns into once the
/// transfer engine "downloads" it. Titles are invented; nothing here names real media.
/// <para>
/// Everything is data, in one place, so a spec can say "the 2160p release" and a reader can find what
/// that means without reading three fakes.
/// </para>
/// </summary>
internal static class World
{
    /// <summary>The name the indexer fake answers to; the journeys create an indexer with this name.</summary>
    public const string IndexerName = "E2E Indexer";

    public const string MovieId = "90001";
    public const string MovieTitle = "Aurora Harbor";
    public const int MovieYear = 2019;

    public const string SecondMovieId = "90002";
    public const string SecondMovieTitle = "Glass Meridian";
    public const int SecondMovieYear = 2021;

    public const string HdrMovieId = "90003";
    public const string HdrMovieTitle = "Obsidian Tide";
    public const int HdrMovieYear = 2022;

    /// <summary>A film whose one release is as a disc is, two sounds and four subtitle tracks, two of them pictures: the player-choices journeys'.</summary>
    public const string TracksMovieId = "90004";
    public const string TracksMovieTitle = "Cobalt Fields";
    public const int TracksMovieYear = 2018;

    public const string SeriesId = "80001";
    public const string SeriesTitle = "Lantern Bay";
    public const int SeriesYear = 2020;

    /// <summary>Season 1 has three aired episodes; season 2 has one aired and one that airs far in the future.</summary>
    public static readonly DateOnly LongAgo = new(2020, 3, 1);

    public static readonly DateOnly FarFuture = new(2098, 1, 1);

    public sealed record Title(string ExternalId, string Name, int Year, bool IsSeries);

    public static readonly IReadOnlyList<Title> Titles =
    [
        new(MovieId, MovieTitle, MovieYear, false),
        new(SecondMovieId, SecondMovieTitle, SecondMovieYear, false),
        new(HdrMovieId, HdrMovieTitle, HdrMovieYear, false),
        new(TracksMovieId, TracksMovieTitle, TracksMovieYear, false),
        new(SeriesId, SeriesTitle, SeriesYear, true),
    ];

    /// <summary>A scripted release and the fixture file its content is.</summary>
    public sealed record Offer(ReleaseCandidate Candidate, string Fixture, string Extension, IReadOnlyList<(string Name, string Fixture)>? Pack = null);

    public static readonly IReadOnlyList<Offer> Offers =
    [
        // Aurora Harbor: a good 1080p release, a 4K HDR one, and one that the default profile refuses.
        Movie("aurora-1080", "Aurora.Harbor.2019.1080p.WEB-DL.DDP5.1.H.264-NORTH", 2_400_000_000, 120, "movie-1080"),
        Movie("aurora-2160", "Aurora.Harbor.2019.2160p.UHD.BluRay.HDR10.HEVC-PEAK", 18_000_000_000, 40, "movie-2160-hdr"),
        Movie("aurora-720", "Aurora.Harbor.2019.720p.HDTV.x264-LOWTIDE", 1_100_000_000, 15, "movie-1080"),
        Movie("aurora-cam", "Aurora.Harbor.2019.CAM.x264-JUNK", 700_000_000, 300, "movie-1080"),

        // Glass Meridian: one release only, so a journey can grab it without choosing.
        Movie("glass-1080", "Glass.Meridian.2021.1080p.WEB-DL.DDP5.1.H.264-NORTH", 2_200_000_000, 80, "movie-1080"),

        // Obsidian Tide exists only as a 4K HDR release: the file that default limits cannot play as it is.
        Movie("obsidian-2160", "Obsidian.Tide.2022.2160p.UHD.BluRay.HDR10.HEVC-PEAK", 20_000_000_000, 35, "movie-2160-hdr"),

        Movie("cobalt-1080", "Cobalt.Fields.2018.1080p.WEB-DL.DDP5.1.H.264-NORTH", 1_900_000_000, 70, "movie-disc"),

        // Lantern Bay season 1, episode by episode.
        Episode("lantern-s01e01", "Lantern.Bay.S01E01.1080p.WEB-DL.DDP5.1.H.264-NORTH", 1, 1, "episode-1"),
        Episode("lantern-s01e02", "Lantern.Bay.S01E02.1080p.WEB-DL.DDP5.1.H.264-NORTH", 1, 2, "episode-2"),
        Episode("lantern-s01e03", "Lantern.Bay.S01E03.1080p.WEB-DL.DDP5.1.H.264-NORTH", 1, 3, "episode-3"),
        // The whole of season 1 as one release: three files in a folder, which is what a season pack is.
        Pack("lantern-s01-pack", "Lantern.Bay.S01.1080p.WEB-DL.DDP5.1.H.264-NORTH", 1,
        [
            ("Lantern.Bay.S01E01.1080p.WEB-DL.mkv", "episode-1"),
            ("Lantern.Bay.S01E02.1080p.WEB-DL.mkv", "episode-2"),
            ("Lantern.Bay.S01E03.1080p.WEB-DL.mkv", "episode-3"),
        ]),
        // A pack whose files say nothing about which episode they are: the import cannot place them and waits for a person.
        Pack("lantern-s02-odd", "Lantern.Bay.S02.1080p.WEB-DL.Odd.Names-NORTH", 2,
        [
            ("part-one.mkv", "episode-1"),
            ("part-two.mkv", "episode-2"),
        ]),
        Episode("lantern-s02e01", "Lantern.Bay.S02E01.1080p.WEB-DL.DDP5.1.H.264-NORTH", 2, 1, "episode-1"),
    ];

    private static Offer Movie(string key, string title, long size, int seeders, string fixture) =>
        new(new ReleaseCandidate(
            key, title, $"magnet:?xt=urn:btih:{key}", ReleaseProtocol.Torrent, size, seeders,
            DateTimeOffset.UtcNow.AddDays(-30), IndexerName, Category: "2000"), fixture, ".mkv");

    private static Offer Pack(string key, string title, int season, IReadOnlyList<(string Name, string Fixture)> files) =>
        new(new ReleaseCandidate(
            key, title, $"magnet:?xt=urn:btih:{key}", ReleaseProtocol.Torrent, 2_700_000_000, 90,
            DateTimeOffset.UtcNow.AddDays(-30), IndexerName, season, EpisodeNumber: null, Category: "5000"),
            files[0].Fixture, ".mkv", files);

    private static Offer Episode(string key, string title, int season, int episode, string fixture) =>
        new(new ReleaseCandidate(
            key, title, $"magnet:?xt=urn:btih:{key}", ReleaseProtocol.Torrent, 900_000_000, 60,
            DateTimeOffset.UtcNow.AddDays(-30), IndexerName, season, episode, Category: "5000"), fixture, ".mkv");

    /// <summary>The series as a provider describes it.</summary>
    public static ProviderMetadataResult SeriesResult() => new(
        SeriesId, SeriesTitle, SeriesTitle, SeriesYear, "A synthetic series about a harbour town.", 45, "en",
        PosterUrl: null, BackdropUrl: null, RawJson: "{\"id\":80001}", Artwork: [],
        Series: new ProviderSeriesDetails(
            Cinomni.Metadata.Contracts.SeriesStatus.Continuing,
            LongAgo,
            LastAired: null,
            SeasonOrders.Official,
            new ProviderExternalIds(SeriesId, "tt9000001", "70001"),
            [
                new ProviderSeason(1, "Season 1", null, 3, LongAgo, null, "s1"),
                new ProviderSeason(2, "Season 2", null, 2, LongAgo.AddYears(1), null, "s2"),
            ],
            [
                Ep(1, 1, LongAgo), Ep(1, 2, LongAgo.AddDays(7)), Ep(1, 3, LongAgo.AddDays(14)),
                Ep(2, 1, LongAgo.AddYears(1)), Ep(2, 2, FarFuture),
            ]));

    /// <summary>A movie as a provider describes it.</summary>
    public static ProviderMetadataResult MovieResult(Title title) => new(
        title.ExternalId, title.Name, title.Name, title.Year, "A synthetic film.", 98, "en",
        PosterUrl: null, BackdropUrl: null, RawJson: $"{{\"id\":{title.ExternalId}}}", Artwork: [],
        ContentRating: RatingOf(title));

    /// <summary>The classification a provider publishes for a title (US ladder), which is what the ceiling journey sorts by.</summary>
    private static string? RatingOf(Title title) => title.ExternalId switch
    {
        MovieId => "PG",
        SecondMovieId => "R",
        HdrMovieId => "R",
        TracksMovieId => "G",
        _ => null,
    };

    private static ProviderEpisode Ep(int season, int number, DateOnly airDate) => new(
        season, number, $"Episode {number}", Overview: null, AbsoluteNumber: null, airDate, AirDateTime: null,
        RuntimeMinutes: 45, StillUrl: null, ExternalId: $"s{season}e{number}", IsSpecial: false);
}
