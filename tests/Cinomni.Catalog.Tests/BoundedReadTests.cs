using Cinomni.Catalog.Application;
using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cinomni.Catalog.Tests;

/// <summary>
/// The reads a page makes instead of taking the whole list: the newest works, a handful by id, and what a tile
/// needs. Each has to answer what the list would have, hide what the list would have hidden, and stay the same size
/// however long the list is.
/// </summary>
public sealed class BoundedReadTests : IAsyncLifetime
{
    private const string Poster = "https://image.tmdb.org/t/p/original/poster.jpg";
    private const string Backdrop = "https://image.tmdb.org/t/p/original/backdrop.jpg";

    private static readonly Viewer Member = new(Uuid7.New(), IsAdministrator: false);
    private static readonly Viewer Administrator = new(Uuid7.New(), IsAdministrator: true);

    private SqlCapture _sql = null!;
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() => _provider = await CatalogTestHost.CreateAsync(
        "cinomni_test_catalog_bounded_reads", services => _sql = SqlCapture.Register(services));

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    // -- the newest works ------------------------------------------------------------------------

    [Fact]
    public async Task The_newest_works_come_newest_first_and_no_more_than_asked_for()
    {
        foreach (var title in new[] { "Alien", "Brazil", "Casablanca", "Dune" })
        {
            await AddMovieAsync(title);
        }

        var recent = await RecentAsync(Member, limit: 3);

        Assert.Equal(["Dune", "Casablanca", "Brazil"], recent.Items.Select(w => w.Title));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(100_000, CatalogPaging.MaxRecent)]
    public async Task How_many_of_the_newest_is_clamped(int asked, int answered)
    {
        for (var i = 0; i < CatalogPaging.MaxRecent + 1; i++)
        {
            await AddMovieAsync($"Film {i}");
        }

        Assert.Equal(answered, (await RecentAsync(Member, asked)).Items.Count);
    }

    [Fact]
    public async Task The_featured_work_is_the_newest_that_can_be_watched_and_has_a_picture()
    {
        // Added in this order; the featured one is older than everything the list shows.
        var watchable = await AddMovieAsync("Watchable", backdrop: Backdrop, available: true);
        var pictured = await AddMovieAsync("Pictured", backdrop: Backdrop);
        await AddMovieAsync("On disk without a picture", available: true);
        var newest = await AddMovieAsync("Newest");

        Assert.Equal(watchable, (await RecentAsync(Member, limit: 2)).Featured!.Id.Value);

        await MarkUnavailableAsync(watchable);
        Assert.Equal(pictured, (await RecentAsync(Member, limit: 2)).Featured!.Id.Value);

        await SetBackdropAsync(watchable, null);
        await SetBackdropAsync(pictured, "");
        Assert.Equal(newest, (await RecentAsync(Member, limit: 2)).Featured!.Id.Value);
    }

    [Fact]
    public async Task Nothing_in_the_catalog_is_nothing_featured()
    {
        var recent = await RecentAsync(Member, limit: 20);

        Assert.Null(recent.Featured);
        Assert.Empty(recent.Items);
    }

    [Fact]
    public async Task A_title_the_viewer_may_not_see_is_neither_among_the_newest_nor_featured()
    {
        var open = await AddMovieAsync("Heat");
        var shelf = await CreateRestrictedShelfAsync("Grown-ups");
        var hidden = await AddMovieAsync("Alien", backdrop: Backdrop, available: true, collection: shelf);

        var member = await RecentAsync(Member, limit: 20);
        Assert.Equal(open, Assert.Single(member.Items).Id.Value);
        Assert.Equal(open, member.Featured!.Id.Value);

        var administrator = await RecentAsync(Administrator, limit: 20);
        Assert.Equal(hidden, administrator.Featured!.Id.Value);

        await GrantAsync(shelf, Member.UserId);
        Assert.Equal([hidden, open], (await RecentAsync(Member, limit: 20)).Items.Select(w => w.Id.Value));
    }

    [Fact]
    public async Task The_newest_works_are_read_with_a_limit_and_never_all_of_them()
    {
        await AddMovieAsync("Heat", backdrop: Backdrop, available: true);
        _sql.Clear();

        await RecentAsync(Member, limit: 20);

        var works = _sql.Statements.Where(sql => sql.Contains("FROM catalog.works", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(works);
        Assert.All(works, sql => Assert.Contains("LIMIT", sql, StringComparison.Ordinal));
        Assert.False(_sql.Touched("catalog.episodes"));
    }

    // -- some works by id ------------------------------------------------------------------------

    [Fact]
    public async Task Works_asked_for_by_id_leave_out_what_is_hidden_exactly_like_what_does_not_exist()
    {
        var heat = await AddMovieAsync("Heat");
        var brazil = await AddMovieAsync("Brazil");
        await AddMovieAsync("Not asked for");
        var shelf = await CreateRestrictedShelfAsync("Grown-ups");
        var hidden = await AddMovieAsync("Alien", collection: shelf);
        Guid[] ids = [heat, hidden, Guid.NewGuid(), brazil, heat];

        Assert.Equal(["Brazil", "Heat"], (await ByIdsAsync(Member, ids)).Select(w => w.Title));
        Assert.Equal(["Alien", "Brazil", "Heat"], (await ByIdsAsync(Administrator, ids)).Select(w => w.Title));
        Assert.Empty(await ByIdsAsync(Member, []));
    }

    [Fact]
    public async Task A_card_has_the_title_and_the_artwork_at_the_size_of_a_tile()
    {
        var pictured = await AddMovieAsync("Heat", poster: Poster, backdrop: Backdrop);
        var bare = await AddMovieAsync("Brazil");

        await using var scope = _provider.CreateAsyncScope();
        var cards = (await scope.ServiceProvider.GetRequiredService<ICatalogQuery>()
            .GetCardsAsync([pictured, bare, Guid.NewGuid()])).ToDictionary(card => card.Id.Value);

        Assert.Equal(2, cards.Count);
        Assert.Equal("Heat", cards[pictured].Title);
        Assert.Equal(WorkKind.Movie, cards[pictured].Kind);
        Assert.StartsWith("https://image.tmdb.org/t/p/w", cards[pictured].PosterSmallUrl, StringComparison.Ordinal);
        Assert.StartsWith("https://image.tmdb.org/t/p/w", cards[pictured].BackdropSmallUrl, StringComparison.Ordinal);
        Assert.Null(cards[bare].PosterSmallUrl);
        Assert.Null(cards[bare].BackdropSmallUrl);
    }

    // -- a search ordered by how well a title answers it -----------------------------------------

    [Fact]
    public async Task Relevance_puts_titles_that_begin_with_the_term_before_titles_that_contain_it()
    {
        // Titles that sort the same whether the database's collation counts spaces or not.
        foreach (var title in new[] { "A Star Is Born", "Star Wars", "Ed Wood", "Star Trek", "Lone Star" })
        {
            await AddMovieAsync(title);
        }

        Assert.Equal(
            ["Star Trek", "Star Wars", "Lone Star", "A Star Is Born"],
            await TitlesAsync(new WorkListQuery(Term: "star", Sort: WorkSort.Relevance)));
    }

    /// <summary>What PostgreSQL has no text for: a NUL, and half a character left by the limit on the length.</summary>
    [Fact]
    public async Task A_search_for_what_cannot_be_text_finds_nothing_instead_of_failing()
    {
        await AddMovieAsync("Star Wars");

        Assert.Equal(["Star Wars"], await TitlesAsync(new WorkListQuery(Term: "st\0ar", Sort: WorkSort.Relevance)));
        Assert.Equal(["Star Wars"], await TitlesAsync(new WorkListQuery(Term: "\0", Sort: WorkSort.Relevance)));
        Assert.Empty(await TitlesAsync(new WorkListQuery(Term: new string('a', WorkListFilter.MaxTermLength - 1) + "\U0001F600")));
        Assert.Empty(await TitlesAsync(new WorkListQuery(Genre: "Dra\0ma")));
    }

    [Fact]
    public async Task Relevance_without_a_term_is_the_order_by_title_and_wildcards_are_literal()
    {
        await AddMovieAsync("Heat");
        await AddMovieAsync("100% Wolf");
        await AddMovieAsync("Wolf 100%");

        Assert.Equal(
            await TitlesAsync(new WorkListQuery()),
            await TitlesAsync(new WorkListQuery(Sort: WorkSort.Relevance)));
        Assert.Equal(
            ["100% Wolf", "Wolf 100%"],
            await TitlesAsync(new WorkListQuery(Term: "100%", Sort: WorkSort.Relevance)));
    }

    // -- helpers ---------------------------------------------------------------------------------

    private async Task<Guid> AddMovieAsync(
        string title,
        string? poster = null,
        string? backdrop = null,
        bool available = false,
        CollectionId? collection = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        var commands = scope.ServiceProvider.GetRequiredService<ICatalogCommands>();
        var added = await commands.AddMovieAsync(title, null, [], collection);
        Assert.True(added.IsSuccess, added.IsFailure ? added.Error.Message : null);
        if (poster is not null || backdrop is not null)
        {
            await commands.AttachMetadataSnapshotAsync(
                added.Value.Value, Uuid7.New(), title, originalLanguage: "en", year: null, runtimeMinutes: null,
                posterUrl: poster, backdropUrl: backdrop, genres: [], overview: null);
        }

        if (available)
        {
            await commands.MarkWorkAvailableAsync(added.Value.Value, Uuid7.New());
        }

        return added.Value.Value;
    }

    private async Task MarkUnavailableAsync(Guid workId)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICatalogCommands>()
            .MarkUnitsUnavailableAsync(workId, [workId], new HashSet<Guid>());
    }

    /// <summary>Directly, because a snapshot without a backdrop keeps the one the work has.</summary>
    private async Task SetBackdropAsync(Guid workId, string? url)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Persistence.CatalogDbContext>().Works
            .Where(work => work.Id == workId)
            .ExecuteUpdateAsync(set => set.SetProperty(work => work.BackdropUrl, url));
    }

    private async Task<CollectionId> CreateRestrictedShelfAsync(string name)
    {
        await using var scope = _provider.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<ICollectionAdministration>()
            .CreateAsync(name, CollectionKind.Movies, CollectionAccessMode.Restricted);
        Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Message : null);
        return created.Value;
    }

    private async Task GrantAsync(CollectionId collection, Guid userId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var granted = await scope.ServiceProvider.GetRequiredService<ICollectionAdministration>()
            .GrantAsync(collection, userId, Administrator.UserId);
        Assert.True(granted.IsSuccess, granted.IsFailure ? granted.Error.Message : null);
    }

    private async Task<RecentWorks> RecentAsync(Viewer viewer, int limit)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogBrowse>().RecentAsync(viewer, limit);
    }

    private async Task<IReadOnlyList<WorkSummary>> ByIdsAsync(Viewer viewer, IReadOnlyCollection<Guid> ids)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICatalogBrowse>().GetByIdsAsync(viewer, ids);
    }

    private async Task<IReadOnlyList<string>> TitlesAsync(WorkListQuery query)
    {
        await using var scope = _provider.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<ICatalogBrowse>()
            .PageAsync(Member, query, 0, CatalogPaging.MaxPageSize);
        return page.Items.Select(w => w.Title).ToList();
    }
}
