using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Persistence;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Library.Contracts;
using Cinomni.Metadata.Contracts;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

internal sealed record HouseholdAccount(Guid Id, string Username, string Token);

/// <summary>A film or series in the household, with the file Library knows for it (none for a series).</summary>
internal sealed record HouseholdWork(Guid Id, string Title, string ExternalId, Guid? AssetId);

/// <summary>
/// One installation, composed as the Host composes it, with a household in it: an administrator, two
/// members whose shelves do not overlap and one of whom has an age ceiling, and a restricted account that
/// holds no grant and the lowest ceiling. Every work-linked fact in the access tests is read against this.
/// <list type="bullet">
/// <item><b>Open Film</b> (rated G) is on the open shelf: everybody sees it.</item>
/// <item><b>Adult Open</b> (rated R) is on the open shelf: above the ceilings of Bea and the restricted account.</item>
/// <item><b>Shelf A Film</b> is on a shelf only Ana holds. <b>Shelf B Film</b> and <b>Shelf B Series</b> are on Bea's.</item>
/// </list>
/// </summary>
internal sealed class Household : IAsyncDisposable
{
    public required InstallationTestHost Host { get; init; }

    public required HouseholdAccount Admin { get; init; }

    /// <summary>A member with the shelf A grant and no ceiling.</summary>
    public required HouseholdAccount Ana { get; init; }

    /// <summary>A member with the shelf B grant and a PG ceiling.</summary>
    public required HouseholdAccount Bea { get; init; }

    /// <summary>No grants, and a G ceiling; may not request.</summary>
    public required HouseholdAccount Kid { get; init; }

    public required HouseholdWork OpenFilm { get; init; }

    public required HouseholdWork AdultOpen { get; init; }

    public required HouseholdWork ShelfAFilm { get; init; }

    public required HouseholdWork ShelfBFilm { get; init; }

    public required HouseholdWork ShelfBSeries { get; init; }

    public required Guid ShelfA { get; init; }

    public required Guid ShelfB { get; init; }

    public IReadOnlyList<HouseholdWork> All => [OpenFilm, AdultOpen, ShelfAFilm, ShelfBFilm, ShelfBSeries];

    /// <summary>The works this account may not see, by the household's own construction.</summary>
    public IReadOnlyList<HouseholdWork> HiddenFrom(HouseholdAccount account) =>
        account.Username switch
        {
            "ana" => [ShelfBFilm, ShelfBSeries],
            "bea" => [ShelfAFilm, AdultOpen],
            "kid" => [ShelfAFilm, ShelfBFilm, ShelfBSeries, AdultOpen],
            _ => [],
        };

    public IReadOnlyList<HouseholdWork> VisibleTo(HouseholdAccount account) =>
        All.Except(HiddenFrom(account)).ToList();

    public static async Task<Household> StartAsync(
        string database, string? root = null, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var host = await InstallationTestHost.StartAsync(
            database,
            // A fixed region, so a ceiling can be set without the metadata settings being configured.
            services => services.AddSingleton<IContentRatingRegion>(new FixedContentRatingRegion("US")),
            configuration,
            root: root);

        await using var scope = host.Services.CreateAsyncScope();
        var provisioning = scope.ServiceProvider.GetRequiredService<IUserProvisioning>();
        var collections = scope.ServiceProvider.GetRequiredService<ICollectionAdministration>();
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogCommands>();
        var library = scope.ServiceProvider.GetRequiredService<ILibraryCommands>();

        var admin = await host.SignInAsync("owner", UserRole.Administrator);
        var ana = await host.SignInAsync("ana", UserRole.Member);
        var bea = await host.SignInAsync("bea", UserRole.Member);
        var kid = await host.SignInAsync("kid", UserRole.Member);

        Assert.True((await provisioning.SetPermissionsAsync(
            new UserId(ana.UserId), new UserPermissions(CanRequest: true, RequestsAutoApproved: false, OpenRequestLimit: 2))).IsSuccess);
        Assert.True((await provisioning.SetPermissionsAsync(
            new UserId(bea.UserId), new UserPermissions(CanRequest: true, RequestsAutoApproved: false, OpenRequestLimit: 0, ContentCeiling: "PG"))).IsSuccess);
        Assert.True((await provisioning.SetPermissionsAsync(
            new UserId(kid.UserId), new UserPermissions(CanRequest: false, RequestsAutoApproved: false, ContentCeiling: "G"))).IsSuccess);

        var shelfA = (await collections.CreateAsync("Shelf A", CollectionKind.Movies, CollectionAccessMode.Restricted)).Value;
        var shelfB = (await collections.CreateAsync("Shelf B", CollectionKind.Mixed, CollectionAccessMode.Restricted)).Value;
        Assert.True((await collections.GrantAsync(shelfA, ana.UserId, admin.UserId)).IsSuccess);
        Assert.True((await collections.GrantAsync(shelfB, bea.UserId, admin.UserId)).IsSuccess);

        var files = Path.Combine(host.Root, "library");
        Directory.CreateDirectory(files);

        async Task<HouseholdWork> MovieAsync(string title, string external, string? rating, CollectionId? shelf)
        {
            var id = (await catalog.AddMovieAsync(title, 2020, [new ExternalId(MetadataProvider.Tmdb, external)], shelf)).Value;
            if (rating is not null)
            {
                var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
                (await db.Works.SingleAsync(w => w.Id == id.Value)).ContentRating = rating;
                await db.SaveChangesAsync();
            }

            var assetId = Guid.NewGuid();
            var path = Path.Combine(files, $"{assetId:N}.mkv");
            await File.WriteAllBytesAsync(path, new byte[256]);
            await library.RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
                assetId,
                id.Value,
                TargetIds: [Guid.NewGuid()],
                FullPath: path,
                Size: 256,
                Container: "matroska",
                Streams:
                [
                    new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false),
                    new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 2, null, null, null, null, true, false),
                ],
                DurationSeconds: 5400,
                Bitrate: 5_000_000));
            return new HouseholdWork(id.Value, title, external, assetId);
        }

        var openFilm = await MovieAsync("Open Film", "9001", "G", null);
        var adultOpen = await MovieAsync("Adult Open", "9002", "R", null);
        var shelfAFilm = await MovieAsync("Shelf A Film", "9003", null, shelfA);
        var shelfBFilm = await MovieAsync("Shelf B Film", "9004", null, shelfB);
        var seriesId = (await catalog.AddSeriesAsync("Shelf B Series", 2019, [new ExternalId(MetadataProvider.Tmdb, "9005")], shelfB)).Value;

        var household = new Household
        {
            Host = host,
            Admin = new HouseholdAccount(admin.UserId, "owner", admin.Token),
            Ana = new HouseholdAccount(ana.UserId, "ana", ana.Token),
            Bea = new HouseholdAccount(bea.UserId, "bea", bea.Token),
            Kid = new HouseholdAccount(kid.UserId, "kid", kid.Token),
            OpenFilm = openFilm,
            AdultOpen = adultOpen,
            ShelfAFilm = shelfAFilm,
            ShelfBFilm = shelfBFilm,
            ShelfBSeries = new HouseholdWork(seriesId.Value, "Shelf B Series", "9005", null),
            ShelfA = shelfA.Value,
            ShelfB = shelfB.Value,
        };
        await household.DrainAsync();
        return household;
    }

    /// <summary>Relays events and runs queued commands until nothing is left, as the workers would.</summary>
    public async Task DrainAsync()
    {
        for (var round = 0; round < 10; round++)
        {
            await using var scope = Host.Services.CreateAsyncScope();
            var published = await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync();
            var processed = await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync();
            if (published == 0 && processed == 0)
            {
                return;
            }
        }
    }

    public Task<HttpResponseMessage> SendAsync(HouseholdAccount? who, HttpMethod method, string uri, object? body = null) =>
        Host.SendAsync(method, uri, who?.Token, body);

    public Task<HttpResponseMessage> GetAsync(HouseholdAccount? who, string uri) => SendAsync(who, HttpMethod.Get, uri);

    /// <summary>Signs in with a password the way the web client does, and returns the raw response.</summary>
    public async Task<HttpResponseMessage> LoginAsync(string username, string password, string? userAgent = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/identity/login")
        {
            Content = JsonContent.Create(new { username, password }),
        };
        if (userAgent is not null)
        {
            request.Headers.UserAgent.ParseAdd(userAgent);
        }

        return await Host.Client.SendAsync(request);
    }

    public async Task<string> TokenAsync(string username, string password, string? userAgent = null)
    {
        using var response = await LoginAsync(username, password, userAgent);
        Assert.True(response.IsSuccessStatusCode, $"sign-in as {username} answered {(int)response.StatusCode}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    public static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
