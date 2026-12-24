using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Cinomni.Acquisition.Persistence;
using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Persistence;
using Cinomni.Host;
using Cinomni.Host.Health;
using Cinomni.Host.Observability;
using Cinomni.Host.RateLimiting;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Library.Contracts;
using Cinomni.Library.Persistence;
using Cinomni.Monitoring.Contracts;
using Cinomni.Monitoring.Persistence;
using Cinomni.Notifications.Contracts;
using Cinomni.Notifications.Persistence;
using Cinomni.Playback.Persistence;
using Cinomni.Requests.Contracts;
using Cinomni.Requests.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cinomni.Perf;

/// <summary>
/// Builds the L2 catalogue: 1,000 films, 100 series, 5,000 episodes and about 6,000 library files with their streams,
/// targets, goals, progress for three viewers, collections with grants, notifications and requests; <c>--films</c> and
/// <c>--series</c> ask for another size, fifty episodes to a series. Everything goes through the
/// modules' own contexts, in the rollup state the product itself maintains, and every id and value is a function of
/// its number, so two seeds are the same catalogue.
/// </summary>
internal sealed class Seeder(Options options)
{
    private const int SeasonsPerSeries = 5;

    private const int EpisodesPerSeason = 10;

    private static readonly string[] Genres =
        ["Drama", "Comedy", "Action", "Thriller", "Sci-Fi", "Documentary", "Animation", "Romance", "Horror", "Crime", "Fantasy", "Family"];

    private static readonly string[] Ratings = ["G", "PG", "PG-13", "R", "TV-14", "TV-MA"];

    private static readonly string[] Words =
        ["amber", "harbour", "silent", "winter", "copper", "orchard", "lantern", "meridian", "paper", "cinder", "velvet", "tundra",
         "mirror", "garden", "falcon", "ember", "ocean", "marble", "signal", "whisper", "iron", "compass", "saffron", "northern"];

    private readonly DateTimeOffset _anchor = options.Get("anchor") is { } text
        ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        : new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero);

    private readonly int _films = options.GetInt("films", 1_000);

    private readonly int _series = options.GetInt("series", 100);

    private readonly Dictionary<string, Guid> _ids = [];

    public async Task<int> RunAsync()
    {
        var database = options.Get("database", Defaults.SeedDatabase);
        var settings = new HostSettings(database, Defaults.DataRoot);
        var watch = Stopwatch.StartNew();

        Console.WriteLine($"seed: database {database}, data {settings.DataRoot}, anchor {_anchor:yyyy-MM-dd}");
        settings.CreateFolders();
        await Fixtures.EnsureAsync();
        await RecreateDatabaseAsync(database);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings.Values().Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
        var observability = builder.AddCinomniObservability();
        builder.Services.AddCinomniModules(builder.Configuration, Defaults.ConnectionString(database));
        builder.Services.AddCinomniHealthChecks(observability);
        builder.Services.AddCinomniRateLimiting();
        await using var app = builder.Build();
        await HostStartup.MigrateFoundationAsync(app.Services);
        await HostStartup.MigrateModulesAndRecoverAsync(app.Services);
        Console.WriteLine($"seed: schemas current after {watch.Elapsed.TotalSeconds:F1}s");

        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var users = await CreateUsersAsync(services.GetRequiredService<IUserProvisioning>());
        var catalog = services.GetRequiredService<CatalogDbContext>();
        var library = services.GetRequiredService<LibraryDbContext>();
        var monitoring = services.GetRequiredService<MonitoringDbContext>();
        var playback = services.GetRequiredService<PlaybackDbContext>();
        foreach (var context in new DbContext[] { catalog, library, monitoring, playback })
        {
            context.ChangeTracker.AutoDetectChangesEnabled = false;
        }

        var collections = await SeedCollectionsAsync(catalog, users);
        var fixtures = new Dictionary<string, FixtureInfo>
        {
            ["direct"] = await Fixtures.DescribeAsync(Fixtures.PathOf(Fixtures.DirectName)),
            ["remux"] = await Fixtures.DescribeAsync(Fixtures.PathOf(Fixtures.RemuxName)),
            ["convert"] = await Fixtures.DescribeAsync(Fixtures.PathOf(Fixtures.ConvertName)),
        };

        var catalogue = await SeedCatalogueAsync(catalog, library, monitoring, settings, collections, fixtures);
        Console.WriteLine(
            $"seed: {catalogue.Counts.Movies} films, {catalogue.Counts.Series} series, {catalogue.Counts.Episodes} episodes, {catalogue.Counts.Assets} assets, "
            + $"{catalogue.Counts.Versions} versions, {catalogue.Counts.Streams} streams, {catalogue.Counts.Targets} targets after {watch.Elapsed.TotalSeconds:F1}s");

        var goals = await SeedGoalsAsync(services.GetRequiredService<AcquisitionDbContext>(), catalogue);
        await SeedPictureAreasAsync(playback, catalogue);
        var progress = await SeedProgressAsync(playback, catalogue, users);
        var other = await SeedNotificationsAndRequestsAsync(services, catalogue, users);
        Console.WriteLine($"seed: {goals} goals, {progress} progress rows, {other.Notifications} notifications, {other.Requests} requests");

        var manifest = Manifest(database, catalogue, users, collections, goals, progress, other);
        var manifestPath = Path.Combine(settings.DataRoot, $"manifest-{database}.json");
        await File.WriteAllTextAsync(manifestPath, Json.Write(manifest));
        Console.WriteLine($"seed: done in {watch.Elapsed.TotalSeconds:F1}s, manifest {manifestPath}");
        return 0;
    }

    private static async Task RecreateDatabaseAsync(string database)
    {
        await using var admin = new NpgsqlConnection(Defaults.ConnectionString("postgres"));
        await admin.OpenAsync();
        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
        await create.ExecuteNonQueryAsync();
    }

    private async Task<Users> CreateUsersAsync(IUserProvisioning provisioning)
    {
        var admin = await provisioning.CreateAdminAsync(Defaults.AdminName, Defaults.ViewerPassword);
        Require(admin.IsSuccess, $"administrator: {admin.Error}");

        var viewers = new List<Guid>();
        for (var number = 1; number <= 3; number++)
        {
            // The third viewer has a content ceiling, so the rating filter is part of what the reads measure.
            var permissions = number == 3
                ? new UserPermissions(CanRequest: true, RequestsAutoApproved: false, OpenRequestLimit: null, ContentCeiling: "PG-13", ContentCeilingRegion: "US")
                : UserPermissions.Default;
            var created = await provisioning.CreateUserAsync(
                Defaults.ViewerName(number), Defaults.ViewerPassword, UserRole.Member, permissions);
            Require(created.IsSuccess, $"viewer {number}: {created.Error}");
            viewers.Add(created.Value.Value);
        }

        return new Users(admin.Value.Value, viewers);
    }

    private async Task<Collections> SeedCollectionsAsync(CatalogDbContext catalog, Users users)
    {
        var now = _anchor.AddDays(-400);
        var family = Fixed(Collection.Create("Family", CollectionKind.Mixed, CollectionAccessMode.Open, 10, now), 1);
        var adult = Fixed(Collection.Create("Late night", CollectionKind.Mixed, CollectionAccessMode.Restricted, 20, now), 2);
        var docs = Fixed(Collection.Create("Documentaries", CollectionKind.Movies, CollectionAccessMode.Open, 30, now), 3);
        if (!await catalog.Collections.AnyAsync(c => c.IsDefault))
        {
            catalog.Collections.Add(DefaultCollection.Create(now));
        }

        catalog.Collections.AddRange(family, adult, docs);

        // Only the first two viewers may open the restricted one: the third (and every other account) sees a catalogue without it.
        catalog.Grants.Add(CollectionGrant.Create(adult.Id, users.Viewers[0], users.Admin, now));
        catalog.Grants.Add(CollectionGrant.Create(adult.Id, users.Viewers[1], users.Admin, now));
        await catalog.SaveChangesAsync();
        return new Collections(family.Id, adult.Id, docs.Id);
    }

    /// <summary>The product's factory gives a collection a random id; the seed gives it a fixed one so that two seeds are the same catalogue.</summary>
    private static Collection Fixed(Collection made, int number) => new()
    {
        Id = Det.Id("collection", number, made.CreatedAt),
        Name = made.Name,
        Kind = made.Kind,
        AccessMode = made.AccessMode,
        IsDefault = made.IsDefault,
        RulePriority = made.RulePriority,
        CreatedAt = made.CreatedAt,
    };

    private async Task<Catalogue> SeedCatalogueAsync(
        CatalogDbContext catalog,
        LibraryDbContext library,
        MonitoringDbContext monitoring,
        HostSettings settings,
        Collections collections,
        Dictionary<string, FixtureInfo> fixtures)
    {
        var work = 0;
        var movieIds = new List<WorkRef>();
        var seriesIds = new List<SeriesRef>();
        var counts = new Counter();
        var tiny = Fixtures.PathOf(Fixtures.TinyName);
        var episodeRefs = new List<EpisodeRef>();

        for (var index = 0; index < _films + _series; index++)
        {
            // The series spread evenly among the films: with the usual sizes, every eleventh title.
            var isSeries = (index + 1L) * _series / (_films + _series) > (long)index * _series / (_films + _series);
            var number = isSeries ? seriesIds.Count + 1 : movieIds.Count + 1;
            var added = _anchor.AddDays(-700).AddHours(index * 11.0);
            var workId = Det.Id(isSeries ? "series" : "movie", number, added);
            var kind = isSeries ? WorkKind.Series : WorkKind.Movie;
            var year = 1950 + Det.Pick(index, 1, 76);
            var title = TitleOf(isSeries, number);

            var entity = new Work
            {
                Id = workId,
                Kind = kind,
                Title = title,
                SortTitle = title.ToLowerInvariant(),
                AddedAt = added,
                Year = year,
                Status = isSeries ? (number % 10 < 3 ? WorkStatus.Continuing : WorkStatus.Ended) : WorkStatus.Released,
                OriginalLanguage = "en",
                ContentRating = Ratings[Det.Pick(index, 2, Ratings.Length)],
                RuntimeMinutes = isSeries ? 45 : 80 + Det.Pick(index, 3, 90),
                Overview = OverviewOf(index),
                StructureProvider = isSeries ? "tvdb" : null,
                CollectionId = CollectionFor(index, number, isSeries, collections),
            };
            entity.Genres = [Genres[Det.Pick(index, 4, Genres.Length)], Genres[Det.Pick(index, 5, Genres.Length)]];
            entity.UpdateArtwork($"https://img.example/poster/{number:D5}.jpg", $"https://img.example/backdrop/{number:D5}.jpg");
            entity.ExternalIdentifiers.Add(new ExternalIdentifier
            {
                Id = Det.Id("ext", index * 2L, added),
                WorkId = workId,
                Provider = isSeries ? MetadataProvider.Tvdb : MetadataProvider.Tmdb,
                Value = (100_000 + index).ToString(CultureInfo.InvariantCulture),
                Kind = kind,
            });
            entity.ExternalIdentifiers.Add(new ExternalIdentifier
            {
                Id = Det.Id("ext", index * 2L + 1, added),
                WorkId = workId,
                Provider = MetadataProvider.Imdb,
                Value = $"tt{2_000_000 + index}",
                Kind = kind,
            });

            if (!isSeries)
            {
                // The first four films are the playable ones: real files, one per way of playing them.
                var playable = number <= 4;
                if (playable)
                {
                    entity.CollectionId = DefaultCollection.Id;
                    entity.ContentRating = "PG";
                    entity.Title = PlayableTitle(number);
                    entity.SortTitle = entity.Title.ToLowerInvariant();
                }

                entity.HasAsset = true;
                catalog.Works.Add(entity);
                var asset = AddMovieAsset(library, monitoring, settings, entity, number, playable, fixtures, tiny, counts);
                movieIds.Add(new WorkRef(workId, asset, entity.CollectionId));
            }
            else
            {
                var reference = AddSeries(catalog, library, monitoring, settings, entity, number, tiny, counts, episodeRefs);
                seriesIds.Add(reference);
            }

            work++;
            if (work % 100 == 0)
            {
                await SaveAsync(catalog, library, monitoring);
            }
        }

        await SaveAsync(catalog, library, monitoring);
        return new Catalogue(movieIds, seriesIds, episodeRefs, counts);
    }

    private static async Task SaveAsync(CatalogDbContext catalog, LibraryDbContext library, MonitoringDbContext monitoring)
    {
        foreach (var context in new DbContext[] { catalog, library, monitoring })
        {
            context.ChangeTracker.DetectChanges();
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
        }
    }

    private Guid CollectionFor(int index, int number, bool isSeries, Collections collections)
    {
        var roll = Det.Fraction(index, 9);
        return roll switch
        {
            < 0.70 => DefaultCollection.Id,
            < 0.85 => collections.Family,
            < 0.95 => collections.Adult,
            _ => isSeries ? collections.Family : collections.Documentaries,
        };
    }

    private static string TitleOf(bool isSeries, int number)
    {
        var first = Words[Det.Pick(number, isSeries ? 11 : 12, Words.Length)];
        var second = Words[Det.Pick(number, isSeries ? 13 : 14, Words.Length)];
        var prefix = isSeries ? "Show" : "Film";
        return $"{prefix} {number:D4} {Capitalise(first)} {Capitalise(second)}";
    }

    private static string PlayableTitle(int number) => number switch
    {
        1 => "Film 0001 Direct Play",
        2 => "Film 0002 Repackage",
        3 => "Film 0003 Conversion",
        _ => "Film 0004 Range Probe",
    };

    private static string Capitalise(string word) => char.ToUpperInvariant(word[0]) + word[1..];

    private static string OverviewOf(int index)
    {
        // A real overview runs from a sentence to a long paragraph; the mean here is about 600 characters.
        var length = 200 + Det.Pick(index, 21, 800);
        var builder = new System.Text.StringBuilder();
        var word = 0;
        while (builder.Length < length)
        {
            builder.Append(Words[Det.Pick(index, 100 + word, Words.Length)]).Append(' ');
            word++;
        }

        return builder.ToString().TrimEnd() + ".";
    }

    private AssetRef AddMovieAsset(
        LibraryDbContext library,
        MonitoringDbContext monitoring,
        HostSettings settings,
        Work movie,
        int number,
        bool playable,
        Dictionary<string, FixtureInfo> fixtures,
        string tiny,
        Counter counts)
    {
        counts.Movies++;
        var assetId = Det.Id("asset-movie", number, movie.AddedAt.AddDays(1));
        var targetId = Det.Id("target-movie", number, movie.AddedAt);
        var folder = $"{movie.Title} ({movie.Year})";

        FixtureInfo? fixture = null;
        var extension = ".mp4";
        if (playable)
        {
            fixture = number switch { 1 => fixtures["direct"], 2 => fixtures["remux"], 3 => fixtures["convert"], _ => fixtures["direct"] };
            extension = number == 2 ? ".mkv" : ".mp4";
        }

        var relative = Path.Combine("Movies", folder, folder + extension);
        var full = Path.Combine(settings.LibraryRoot, relative);
        Fixtures.HardLink(fixture?.Path ?? tiny, full);

        var profile = fixture is null ? ProfileOf(number, isEpisode: false) : ProfileOfFixture(fixture, number);
        var asset = MediaAsset.Create(assetId, movie.Id, movie.AddedAt.AddDays(1));
        var versionIndex = 0;

        // A quarter of the films were upgraded once: the earlier file is history, and is kept as a retired version.
        if (!playable && Det.Fraction(number, 31) < 0.60)
        {
            var oldPath = Path.Combine(settings.LibraryRoot, "Movies", folder, folder + ".old.mkv");
            var old = MediaVersion.Create(
                assetId, Path.GetFileName(oldPath), oldPath, profile.Size / 2, MediaQuality.FromPicture(1280, 720), null,
                ProfileOf(number + 7, isEpisode: false).Streams, profile.Duration, profile.Bitrate / 2);
            asset.AddVersion(old);
            counts.Versions++;
            counts.Streams += old.Streams.Count;
            versionIndex = 1;
        }

        var current = MediaVersion.Create(
            assetId, relative, full, profile.Size, MediaQuality.FromPicture(null, profile.Height), null, profile.Streams, profile.Duration, profile.Bitrate);
        if (versionIndex == 0)
        {
            asset.AddVersion(current);
        }
        else
        {
            asset.PlayFrom(current, movie.AddedAt.AddDays(30));
        }

        counts.Versions++;
        counts.Streams += current.Streams.Count;
        counts.Current.Add((current.Id, assetId, profile.Height));
        asset.LinkTarget(targetId);
        asset.LinkUnit(movie.Id);
        library.Assets.Add(asset);
        counts.Assets++;

        monitoring.MonitoredTargets.Add(new MonitoredTarget
        {
            Id = targetId,
            WorkId = movie.Id,
            Kind = TargetKind.Movie,
            TargetRef = movie.Id,
            Monitored = Det.Fraction(number, 33) < 0.7,
            Mode = MonitoringMode.All,
            IsMissing = false,
            CreatedAt = movie.AddedAt,
        });
        counts.Targets++;
        counts.Goals.Add((targetId, movie.Id, movie.Id, assetId, movie.AddedAt));
        return new AssetRef(assetId, movie.Id, current.Id);
    }

    private SeriesRef AddSeries(
        CatalogDbContext catalog,
        LibraryDbContext library,
        MonitoringDbContext monitoring,
        HostSettings settings,
        Work series,
        int number,
        string tiny,
        Counter counts,
        List<EpisodeRef> episodeRefs)
    {
        counts.Series++;
        var continuing = series.Status == WorkStatus.Continuing;
        var rootTarget = Det.Id("target-series", number, series.AddedAt);
        monitoring.MonitoredTargets.Add(new MonitoredTarget
        {
            Id = rootTarget,
            WorkId = series.Id,
            Kind = TargetKind.Series,
            TargetRef = series.Id,
            Monitored = true,
            Mode = MonitoringMode.All,
            CreatedAt = series.AddedAt,
        });
        counts.Targets++;

        var available = 0;
        var episodes = new List<EpisodeRef>();
        for (var seasonNumber = 1; seasonNumber <= SeasonsPerSeries; seasonNumber++)
        {
            var seasonId = Det.Id("season", number * 100L + seasonNumber, series.AddedAt);
            var seasonTarget = Det.Id("target-season", number * 100L + seasonNumber, series.AddedAt);
            catalog.Seasons.Add(new Season
            {
                Id = seasonId,
                WorkId = series.Id,
                Number = seasonNumber,
                Title = $"Season {seasonNumber}",
                ExpectedEpisodeCount = EpisodesPerSeason,
                AddedAt = series.AddedAt,
            });
            monitoring.MonitoredTargets.Add(new MonitoredTarget
            {
                Id = seasonTarget,
                WorkId = series.Id,
                Kind = TargetKind.Season,
                TargetRef = seasonId,
                ParentTargetId = rootTarget,
                Monitored = true,
                Mode = MonitoringMode.All,
                SeasonNumber = seasonNumber,
                CreatedAt = series.AddedAt,
            });
            counts.Targets++;

            for (var ep = 1; ep <= EpisodesPerSeason; ep++)
            {
                var key = number * 10_000L + seasonNumber * 100 + ep;
                var episodeId = Det.Id("episode", key, series.AddedAt);
                var targetId = Det.Id("target-episode", key, series.AddedAt);

                // A continuing series airs its last season weekly, ending a few weeks from the anchor; the rest is old.
                DateTimeOffset air;
                if (continuing && seasonNumber == SeasonsPerSeries)
                {
                    air = _anchor.AddDays(-35 + 7 * (ep - 1)).AddHours(20);
                }
                else
                {
                    air = _anchor.AddDays(-600 + (seasonNumber - 1) * 90 + ep * 7 - number).AddHours(20);
                }

                var aired = air <= _anchor;
                var hasAsset = aired && Det.Fraction(key, 41) < 0.90;
                var episode = new Episode
                {
                    Id = episodeId,
                    SeasonId = seasonId,
                    WorkId = series.Id,
                    SeasonNumber = seasonNumber,
                    Number = ep,
                    AbsoluteNumber = (seasonNumber - 1) * EpisodesPerSeason + ep,
                    Title = $"Episode {ep} of season {seasonNumber}",
                    AirDate = DateOnly.FromDateTime(air.UtcDateTime),
                    AirDateTime = air,
                    RuntimeMinutes = 44,
                    AddedAt = series.AddedAt,
                };
                if (hasAsset)
                {
                    episode.MarkAvailable();
                    available++;
                }

                catalog.Episodes.Add(episode);
                counts.Episodes++;

                monitoring.MonitoredTargets.Add(new MonitoredTarget
                {
                    Id = targetId,
                    WorkId = series.Id,
                    Kind = TargetKind.Episode,
                    TargetRef = episodeId,
                    ParentTargetId = seasonTarget,
                    Monitored = true,
                    Mode = MonitoringMode.All,
                    IsMissing = aired && !hasAsset,
                    SeasonNumber = seasonNumber,
                    EpisodeNumber = ep,
                    AbsoluteNumber = (seasonNumber - 1) * EpisodesPerSeason + ep,
                    AirDate = air,
                    PublishedAirDate = DateOnly.FromDateTime(air.UtcDateTime),
                    EpisodeTitle = episode.Title,
                    CreatedAt = series.AddedAt,
                });
                counts.Targets++;

                if (!hasAsset)
                {
                    if (aired)
                    {
                        counts.Goals.Add((targetId, series.Id, episodeId, null, air));
                    }

                    episodes.Add(new EpisodeRef(episodeId, series.Id, seasonNumber, ep, null, aired));
                    continue;
                }

                var assetId = Det.Id("asset-episode", key, air.AddDays(1));
                counts.Goals.Add((targetId, series.Id, episodeId, assetId, air));
                var folder = Path.Combine("Series", $"{series.Title} ({series.Year})", $"Season {seasonNumber:D2}");
                var relative = Path.Combine(folder, $"{series.Title} - S{seasonNumber:D2}E{ep:D2}.mp4");
                var full = Path.Combine(settings.LibraryRoot, relative);
                Fixtures.HardLink(tiny, full);
                var profile = ProfileOf((int)key, isEpisode: true);
                var asset = MediaAsset.Create(assetId, series.Id, air.AddDays(1));
                var version = MediaVersion.Create(
                    assetId, relative, full, profile.Size, MediaQuality.FromPicture(null, profile.Height), null, profile.Streams, profile.Duration, profile.Bitrate);
                asset.AddVersion(version);
                asset.LinkTarget(targetId);
                asset.LinkUnit(episodeId);
                library.Assets.Add(asset);
                counts.Assets++;
                counts.Versions++;
                counts.Streams += version.Streams.Count;
                counts.Current.Add((version.Id, assetId, profile.Height));
                episodes.Add(new EpisodeRef(episodeId, series.Id, seasonNumber, ep, assetId, aired));
            }
        }

        series.EpisodeCount = SeasonsPerSeries * EpisodesPerSeason;
        series.AvailableEpisodeCount = available;
        series.HasAsset = available > 0;
        catalog.Works.Add(series);
        episodeRefs.AddRange(episodes);
        return new SeriesRef(series.Id, series.CollectionId, episodes);
    }

    private sealed record Profile(IReadOnlyList<MediaStreamInput> Streams, int Height, long Size, double Duration, long Bitrate);

    /// <summary>What a typical imported file looks like: mostly 1080p H.264, some HEVC, a few 4K HDR, one or two audio tracks and subtitles.</summary>
    private static Profile ProfileOf(int number, bool isEpisode)
    {
        var roll = Det.Fraction(number, 51);
        (string Codec, int Width, int Height, VideoRangeType? Range, int BitDepth) video = roll switch
        {
            < 0.50 => ("h264", 1920, 1080, Det.Fraction(number, 52) < 0.15 ? null : VideoRangeType.Sdr, 8),
            < 0.70 => ("hevc", 1920, 1080, VideoRangeType.Sdr, 8),
            < 0.80 => ("hevc", 3840, 2160, VideoRangeType.Hdr10, 10),
            _ => ("h264", 1280, 720, VideoRangeType.Sdr, 8),
        };
        var duration = isEpisode ? 1320 + Det.Pick(number, 53, 1700) : 5400 + Det.Pick(number, 53, 3000);
        var bitrate = video.Height >= 2000 ? 24_000_000L : video.Height >= 1000 ? 8_000_000L : 4_000_000L;
        var streams = new List<MediaStreamInput>
        {
            new(0, MediaStreamType.Video, video.Codec, null, null, video.Width, video.Height, video.BitDepth, video.Range, true, false),
            new(1, MediaStreamType.Audio, Det.Fraction(number, 54) < 0.5 ? "aac" : "eac3", "eng", 6, null, null, null, null, true, false),
        };
        if (Det.Fraction(number, 55) < 0.5)
        {
            streams.Add(new MediaStreamInput(2, MediaStreamType.Audio, "ac3", "spa", 6, null, null, null, null, false, false));
        }

        streams.Add(new MediaStreamInput(streams.Count, MediaStreamType.Subtitle, "subrip", "eng", null, null, null, null, null, false, false));
        if (Det.Fraction(number, 56) < 0.5)
        {
            streams.Add(new MediaStreamInput(streams.Count, MediaStreamType.Subtitle, "subrip", "spa", null, null, null, null, null, false, false));
        }

        return new Profile(streams, video.Height, (long)(duration * (double)bitrate / 8), duration, bitrate);
    }

    private static Profile ProfileOfFixture(FixtureInfo fixture, int number)
    {
        // The probe film leaves the range unset, so playing it asks the file; the other three say SDR as an import would.
        var range = number == 4 ? (VideoRangeType?)null : VideoRangeType.Sdr;
        var streams = new List<MediaStreamInput>
        {
            new(0, MediaStreamType.Video, fixture.VideoCodec, null, null, fixture.Width, fixture.Height, 8, range, true, false),
            new(1, MediaStreamType.Audio, fixture.AudioCodec, "eng", fixture.AudioChannels, null, null, null, null, true, false),
        };
        return new Profile(streams, fixture.Height, fixture.Size, fixture.DurationSeconds, fixture.Bitrate);
    }

    /// <summary>
    /// An installed library has had its black bars looked for: the Host does it once per file in the background, with one
    /// FFmpeg each, after files land. A catalogue without these rows would spend the measurement on that backlog, so they are
    /// written as already decided; the backlog itself is measured on its own in the run.
    /// </summary>
    private async Task SeedPictureAreasAsync(PlaybackDbContext playback, Catalogue catalogue)
    {
        var done = 0;
        foreach (var (version, asset, height) in catalogue.Counts.Current)
        {
            var row = PictureArea.Request(version, asset, _anchor.AddDays(-30));
            row.Decide(height * 16 / 9, height, new PictureAreaVerdict(PictureAreaOutcome.NoBars, null, "No black bars were found.", 6), _anchor.AddDays(-30));
            playback.PictureAreas.Add(row);
            if (++done % 500 == 0)
            {
                await playback.SaveChangesAsync();
                playback.ChangeTracker.Clear();
            }
        }

        await playback.SaveChangesAsync();
        playback.ChangeTracker.Clear();
    }

    /// <summary>
    /// The library as one that Cinomni acquired itself: a finished goal for everything that has a file, and one for every
    /// aired episode without: four in five still searching, the rest given up. None is in the middle of a download, so
    /// nothing is supervised while the tool measures.
    /// </summary>
    private async Task<int> SeedGoalsAsync(AcquisitionDbContext acquisition, Catalogue catalogue)
    {
        var made = 0;
        async Task AddAsync(Guid target, Guid work, Guid unit, Guid? asset, DateTimeOffset at)
        {
            var goal = AcquisitionIntent.Create(target, work, "All", at, maxAttempts: 1, unit);
            goal.Plan(at.AddMinutes(1));
            if (asset is { } arrived)
            {
                goal.MarkSatisfiedExternally(arrived, at.AddHours(2));
            }
            else if (made % 5 == 0)
            {
                goal.SelectCandidate(unit, $"perf:{unit}", "https://indexer.example/release", at.AddHours(1));
                goal.MarkDownloadFailed("The release could not be downloaded.", at.AddHours(3));
            }

            acquisition.Intents.Add(goal);
            if (++made % 500 == 0)
            {
                await acquisition.SaveChangesAsync();
                acquisition.ChangeTracker.Clear();
            }
        }

        foreach (var goal in catalogue.Counts.Goals)
        {
            await AddAsync(goal.Target, goal.Work, goal.Unit, goal.Asset, goal.At);
        }

        await acquisition.SaveChangesAsync();
        acquisition.ChangeTracker.Clear();
        return made;
    }

    private async Task<int> SeedProgressAsync(PlaybackDbContext playback, Catalogue catalogue, Users users)
    {
        var rows = 0;
        for (var v = 0; v < users.Viewers.Count; v++)
        {
            var viewer = users.Viewers[v];
            var seen = new HashSet<Guid>();

            // Twelve films part way through, eighty finished.
            for (var i = 0; i < 92; i++)
            {
                var movie = catalogue.Movies[10 + Det.Pick(v, 1000 + i, _films - 10)];
                if (!seen.Add(movie.Asset.Asset))
                {
                    continue;
                }

                var duration = TimeSpan.FromMinutes(100).Ticks;
                var finished = i >= 12;
                var position = finished ? (long)(duration * 0.97) : (long)(duration * (0.1 + 0.7 * Det.Fraction(v, 2000 + i)));
                var progress = PlaybackProgress.Create(viewer, movie.Asset.Asset, _anchor.AddDays(-Det.Pick(v, 3000 + i, 30)));
                progress.Record(position, duration, null, null, _anchor.AddDays(-Det.Pick(v, 3000 + i, 30)).AddHours(-i % 7));
                progress.Correlate(movie.Id, movie.Id);
                playback.Progress.Add(progress);
                rows++;
            }

            // Fifteen series followed: the first episodes finished, and for some the next one started.
            for (var s = 0; s < 15; s++)
            {
                var series = catalogue.Series[Det.Pick(v, 4000 + s, catalogue.Series.Count)];
                var playable = series.Episodes.Where(e => e.Asset is not null).OrderBy(e => e.Season).ThenBy(e => e.Number).ToList();
                if (playable.Count < 4)
                {
                    continue;
                }

                var watched = 3 + Det.Pick(v, 5000 + s, Math.Min(30, playable.Count - 2));
                for (var e = 0; e < watched; e++)
                {
                    var episode = playable[e];
                    if (!seen.Add(episode.Asset!.Value))
                    {
                        continue;
                    }

                    var duration = TimeSpan.FromMinutes(44).Ticks;
                    var at = _anchor.AddDays(-5 - Det.Pick(v, 6000 + s, 60)).AddHours(-e);
                    var progress = PlaybackProgress.Create(viewer, episode.Asset!.Value, at);
                    progress.Record((long)(duration * 0.96), duration, null, null, at);
                    progress.Correlate(series.Id, episode.Id);
                    playback.Progress.Add(progress);
                    rows++;
                }

                if (s % 3 == 0 && watched < playable.Count && seen.Add(playable[watched].Asset!.Value))
                {
                    var episode = playable[watched];
                    var duration = TimeSpan.FromMinutes(44).Ticks;
                    var at = _anchor.AddDays(-Det.Pick(v, 7000 + s, 5));
                    var progress = PlaybackProgress.Create(viewer, episode.Asset!.Value, at);
                    progress.Record((long)(duration * 0.4), duration, null, null, at);
                    progress.Correlate(series.Id, episode.Id);
                    playback.Progress.Add(progress);
                    rows++;
                }
            }

            await playback.SaveChangesAsync();
            playback.ChangeTracker.Clear();
        }

        return rows;
    }

    private async Task<(int Notifications, int Requests)> SeedNotificationsAndRequestsAsync(
        IServiceProvider services, Catalogue catalogue, Users users)
    {
        var notifications = services.GetRequiredService<NotificationsDbContext>();
        var requests = services.GetRequiredService<RequestsDbContext>();

        string[] types = ["import.completed", "download.failed", "request.approved", "subtitle.obtained", "library.scan", "indexer.degraded"];
        var made = new List<NotificationRecord>();
        for (var i = 0; i < 300; i++)
        {
            var at = _anchor.AddHours(-i * 3);
            var recipient = i % 3 == 0 ? users.Viewers[i / 3 % 3] : (Guid?)null;
            var adminOnly = i % 3 == 1;
            var movie = catalogue.Movies[Det.Pick(i, 1, _films)];
            made.Add(NotificationRecord.Create(
                $"perf:{i}", types[i % types.Length], (NotificationSeverity)(1 + i % 4),
                $"Notice {i}", $"Something happened to a title, number {i}.", movie.Id, adminOnly, at, recipient));
        }

        notifications.Notifications.AddRange(made);
        await notifications.SaveChangesAsync();

        for (var i = 0; i < 100; i++)
        {
            var reader = i % 2 == 0 ? users.Admin : users.Viewers[i % 3];
            if (made[i].AdminOnly && reader != users.Admin || made[i].RecipientUserId is { } who && who != reader)
            {
                continue;
            }

            notifications.Reads.Add(NotificationReadRecord.Create(made[i].Id, reader, _anchor.AddHours(-i)));
        }

        await notifications.SaveChangesAsync();

        var count = 0;
        for (var i = 0; i < 60; i++)
        {
            var viewer = i % 3;
            var request = MediaRequestRecord.Create(
                new SubmitMediaRequest(
                    $"Requested title {i:D3}", 2000 + i % 25, "tmdb", (900_000 + i).ToString(CultureInfo.InvariantCulture),
                    users.Viewers[viewer], Defaults.ViewerName(viewer + 1), Kind: i % 4 == 0 ? MediaRequestKind.Series : MediaRequestKind.Movie),
                _anchor.AddDays(-i));
            if (i % 5 == 1)
            {
                request.Approve(users.Admin, _anchor.AddDays(-i + 1));
            }
            else if (i % 5 == 2)
            {
                request.Reject(users.Admin, "Already on the way.", _anchor.AddDays(-i + 1));
            }

            requests.MediaRequests.Add(request);
            count++;
        }

        await requests.SaveChangesAsync();
        return (made.Count, count);
    }

    private JsonObject Manifest(
        string database, Catalogue catalogue, Users users, Collections collections, int goals, int progress, (int Notifications, int Requests) other)
    {
        var playable = new JsonObject
        {
            ["direct"] = AssetJson(catalogue.Movies[0].Asset),
            ["remux"] = AssetJson(catalogue.Movies[1].Asset),
            ["convert"] = AssetJson(catalogue.Movies[2].Asset),
            ["probe"] = AssetJson(catalogue.Movies[3].Asset),
        };
        var seriesWithAssets = catalogue.Series.Where(s => s.Episodes.Count(e => e.Asset is not null) >= 20).Take(5)
            .Select(s => (JsonNode)s.Id.ToString()).ToArray();
        return new JsonObject
        {
            ["database"] = database,
            ["anchor"] = _anchor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["counts"] = new JsonObject
            {
                ["movies"] = catalogue.Counts.Movies,
                ["series"] = catalogue.Counts.Series,
                ["episodes"] = catalogue.Counts.Episodes,
                ["assets"] = catalogue.Counts.Assets,
                ["versions"] = catalogue.Counts.Versions,
                ["streams"] = catalogue.Counts.Streams,
                ["targets"] = catalogue.Counts.Targets,
                ["goals"] = goals,
                ["progress"] = progress,
                ["notifications"] = other.Notifications,
                ["requests"] = other.Requests,
            },
            ["users"] = new JsonObject
            {
                ["admin"] = Defaults.AdminName,
                ["viewers"] = new JsonArray(Enumerable.Range(1, 3).Select(n => (JsonNode)Defaults.ViewerName(n)).ToArray()),
                ["adminId"] = users.Admin.ToString(),
            },
            ["collections"] = new JsonObject
            {
                ["family"] = collections.Family.ToString(),
                ["restricted"] = collections.Adult.ToString(),
                ["documentaries"] = collections.Documentaries.ToString(),
            },
            ["playable"] = playable,
            ["seriesWithManyEpisodes"] = new JsonArray(seriesWithAssets),
        };
    }

    private static JsonObject AssetJson(AssetRef asset) => new()
    {
        ["assetId"] = asset.Asset.ToString(),
        ["workId"] = asset.Work.ToString(),
    };

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("seed: " + message);
        }
    }

    private sealed record Users(Guid Admin, IReadOnlyList<Guid> Viewers);

    private sealed record Collections(Guid Family, Guid Adult, Guid Documentaries);

    private sealed record AssetRef(Guid Asset, Guid Work, Guid Version);

    private sealed record WorkRef(Guid Id, AssetRef Asset, Guid Collection);

    private sealed record EpisodeRef(Guid Id, Guid Work, int Season, int Number, Guid? Asset, bool Aired);

    private sealed record SeriesRef(Guid Id, Guid Collection, IReadOnlyList<EpisodeRef> Episodes);

    private sealed record Catalogue(IReadOnlyList<WorkRef> Movies, IReadOnlyList<SeriesRef> Series, IReadOnlyList<EpisodeRef> Episodes, Counter Counts);

    private sealed class Counter
    {
        public int Movies { get; set; }

        public int Series { get; set; }

        public int Episodes { get; set; }

        public int Assets { get; set; }

        public int Versions { get; set; }

        public int Streams { get; set; }

        public int Targets { get; set; }

        /// <summary>The version each asset plays and its frame height, for the picture-area rows an installed library already has.</summary>
        public List<(Guid Version, Guid Asset, int Height)> Current { get; } = [];

        /// <summary>What had to be found: the target, what it is of, and the asset that ended the search if one did.</summary>
        public List<(Guid Target, Guid Work, Guid Unit, Guid? Asset, DateTimeOffset At)> Goals { get; } = [];
    }
}
