using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Persistence;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Cinomni.Catalog.Tests;

/// <summary>
/// A metadata snapshot brings the cross-references its provider publishes, and enrichment is where
/// the work learns them. Until it did, a movie added from a TMDB search hit only ever knew its TMDB id,
/// so every search for it went out by text alone and every subtitle lookup lacked the IMDb id it keys on.
/// <para>
/// What a snapshot may not do is just as much the point: it adds an id the work does not have, but it
/// never replaces one the work already has, never takes an id another work of the same kind holds, and
/// never stores a value that is not the shape that provider's ids have. A snapshot is provider input.
/// </para>
/// </summary>
public sealed class ExternalIdEnrichmentTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_catalog_external_ids";

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() => _provider = await CatalogTestHost.CreateAsync(Database);

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task Enrichment_gives_a_movie_the_imdb_id_its_snapshot_carries()
    {
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));

        await EnrichAsync(work, Uuid7.New(),
            new ExternalId(MetadataProvider.Imdb, "tt2543164"), new ExternalId(MetadataProvider.Tmdb, "329865"));

        var ids = await ExternalIdsAsync(work);
        Assert.Contains(new ExternalId(MetadataProvider.Imdb, "tt2543164"), ids);
        // The id the work was added with is not duplicated by the snapshot repeating it.
        Assert.Single(ids, id => id.Provider == MetadataProvider.Tmdb);
    }

    [Fact]
    public async Task Enrichment_never_replaces_an_id_the_work_already_has()
    {
        var work = await AddMovieAsync(
            "Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"), new ExternalId(MetadataProvider.Imdb, "tt2543164"));

        await EnrichAsync(work, Uuid7.New(), new ExternalId(MetadataProvider.Imdb, "tt9999999"));

        var imdb = Assert.Single(await ExternalIdsAsync(work), id => id.Provider == MetadataProvider.Imdb);
        Assert.Equal("tt2543164", imdb.Value);
    }

    [Fact]
    public async Task An_id_another_work_of_the_same_kind_holds_is_left_with_it_and_the_rest_still_applies()
    {
        var first = await AddMovieAsync(
            "Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"), new ExternalId(MetadataProvider.Imdb, "tt2543164"));
        var duplicate = await AddMovieAsync("Arrival (copy)", new ExternalId(MetadataProvider.Tmdb, "1"));

        await EnrichAsync(duplicate, Uuid7.New(), new ExternalId(MetadataProvider.Imdb, "tt2543164"), title: "Enriched");

        Assert.DoesNotContain(await ExternalIdsAsync(duplicate), id => id.Provider == MetadataProvider.Imdb);
        Assert.Contains(new ExternalId(MetadataProvider.Imdb, "tt2543164"), await ExternalIdsAsync(first));
        // The conflict costs only that id: the rest of the snapshot is applied as before.
        Assert.Equal("Enriched", (await WorkAsync(duplicate)).Title);
    }

    [Theory]
    [InlineData(MetadataProvider.Imdb, "")]
    [InlineData(MetadataProvider.Imdb, "2543164")]
    [InlineData(MetadataProvider.Imdb, "tt25431x4")]
    [InlineData(MetadataProvider.Imdb, "tt2543164&imdbid=1")]
    [InlineData(MetadataProvider.Imdb, "tt12345678901")]
    [InlineData(MetadataProvider.Tvdb, "tt2543164")]
    [InlineData(MetadataProvider.Tvdb, "-1")]
    [InlineData(MetadataProvider.Tmdb, "0")]
    public async Task A_value_that_is_not_the_shape_of_that_providers_ids_is_not_stored(MetadataProvider provider, string value)
    {
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.TvMaze, "1"));

        await EnrichAsync(work, Uuid7.New(), new ExternalId(provider, value));

        Assert.DoesNotContain(await ExternalIdsAsync(work), id => id.Provider == provider);
    }

    [Fact]
    public async Task Re_applying_the_same_snapshot_changes_nothing()
    {
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));
        var snapshot = Uuid7.New();
        var imdb = new ExternalId(MetadataProvider.Imdb, "tt2543164");

        await EnrichAsync(work, snapshot, imdb);
        await EnrichAsync(work, snapshot, imdb);

        Assert.Single(await ExternalIdsAsync(work), id => id.Provider == MetadataProvider.Imdb);
    }

    [Fact]
    public async Task A_snapshot_that_carries_no_ids_leaves_the_works_ids_alone()
    {
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));

        await EnrichAsync(work, Uuid7.New());

        Assert.Equal([new ExternalId(MetadataProvider.Tmdb, "329865")], await ExternalIdsAsync(work));
    }

    [Fact]
    public async Task A_snapshot_that_arrives_after_the_title_was_removed_gives_it_nothing()
    {
        // A refresh queued before the removal still runs after it. Removal strips a work's ids so the
        // title can be added again; an id put back here would make the next add find the removed work.
        var imdb = new ExternalId(MetadataProvider.Imdb, "tt2543164");
        var removed = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));
        await RemoveAsync(removed);

        await EnrichAsync(removed, Uuid7.New(), imdb);

        Assert.Empty(await StoredIdsAsync(removed));
        var again = await AddMovieAsync("Arrival", imdb);
        Assert.NotEqual(removed, again);
        Assert.Contains(imdb, await ExternalIdsAsync(again));
    }

    [Fact]
    public async Task A_removal_committed_while_enrichment_waits_for_the_work_is_seen_by_it()
    {
        // Warm the query path first: a first query that takes longer to compile than the removal takes
        // to commit would read after it, and the test would pass on timing rather than on the lock.
        await EnrichAsync(await AddMovieAsync("Warm-up", new ExternalId(MetadataProvider.Tmdb, "2")), Uuid7.New());
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));

        // Another transaction removes the work the way RemoveWorkAsync does, holding the row meanwhile.
        await using var removal = new NpgsqlConnection(CatalogTestHost.ConnectionStringFor(Database));
        await removal.OpenAsync();
        await using var transaction = await removal.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT 1 FROM catalog.works WHERE id = @id FOR UPDATE; "
            + "UPDATE catalog.works SET removed_at = now() WHERE id = @id; "
            + "DELETE FROM catalog.external_identifiers WHERE work_id = @id;", removal, transaction))
        {
            command.Parameters.AddWithValue("id", work.Value);
            await command.ExecuteNonQueryAsync();
        }

        // Wait until the enrichment is blocked on a lock. Without a lock of its own it has read the work
        // as it was before the removal by then, and is only stuck on its write; with one, it is waiting
        // before it reads anything.
        var enrichment = EnrichAsync(work, Uuid7.New(), new ExternalId(MetadataProvider.Imdb, "tt2543164"));
        await WaitForALockWaitAsync(enrichment);
        Assert.False(enrichment.IsCompleted);

        await transaction.CommitAsync();
        await enrichment;

        Assert.Empty(await StoredIdsAsync(work));
    }

    [Fact]
    public async Task A_removal_that_waits_for_an_enrichment_strips_the_ids_it_gave()
    {
        await RemoveAsync(await AddMovieAsync("Warm-up", new ExternalId(MetadataProvider.Tmdb, "2")));
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));

        // Another transaction enriches the work the way AttachMetadataSnapshotAsync does, holding the row.
        await using var enrichment = new NpgsqlConnection(CatalogTestHost.ConnectionStringFor(Database));
        await enrichment.OpenAsync();
        await using var transaction = await enrichment.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT 1 FROM catalog.works WHERE id = @id FOR UPDATE; "
            + "INSERT INTO catalog.external_identifiers (id, work_id, provider, value, kind) "
            + "VALUES (gen_random_uuid(), @id, 'Imdb', 'tt2543164', 'Movie');", enrichment, transaction))
        {
            command.Parameters.AddWithValue("id", work.Value);
            await command.ExecuteNonQueryAsync();
        }

        var removal = RemoveAsync(work);
        await WaitForALockWaitAsync(removal);
        Assert.False(removal.IsCompleted);

        await transaction.CommitAsync();
        await removal;

        Assert.Empty(await StoredIdsAsync(work));
    }

    [Fact]
    public async Task A_scope_that_already_tracks_the_work_applies_its_snapshot_over_what_another_committed()
    {
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));

        // A command batch runs several commands in one scope, and a unit of work that committed keeps
        // tracking what it wrote: the next read of that work in the scope hands back the same instance.
        await using var batch = _provider.CreateAsyncScope();
        var commands = batch.ServiceProvider.GetRequiredService<ICatalogCommands>();
        await commands.AttachMetadataSnapshotAsync(work.Value, Uuid7.New(), "Arrival", "en", 2016, 116, null, null);

        await EnrichAsync(work, Uuid7.New(), [], "Story of Your Life");

        var last = Uuid7.New();
        await commands.AttachMetadataSnapshotAsync(work.Value, last, "Arrival", "en", 2016, 116, null, null);

        // The work says what the snapshot it records says, not what the other scope left behind.
        var stored = await WorkAsync(work);
        Assert.Equal(last, stored.MetadataSnapshotId);
        Assert.Equal("Arrival", stored.Title);
    }

    [Fact]
    public async Task Removing_an_enriched_title_frees_the_ids_it_was_given()
    {
        var imdb = new ExternalId(MetadataProvider.Imdb, "tt2543164");
        var work = await AddMovieAsync("Arrival", new ExternalId(MetadataProvider.Tmdb, "329865"));
        await EnrichAsync(work, Uuid7.New(), imdb);

        await RemoveAsync(work);

        Assert.Empty(await StoredIdsAsync(work));
        Assert.NotEqual(work, await AddMovieAsync("Arrival", imdb));
    }

    private static async Task WaitForALockWaitAsync(Task enrichment)
    {
        await using var observer = new NpgsqlConnection(CatalogTestHost.ConnectionStringFor(Database));
        await observer.OpenAsync();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline && !enrichment.IsCompleted)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                observer);
            if ((long)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        Assert.Fail("The enrichment never waited on the row the removal holds.");
    }

    private async Task RemoveAsync(WorkId work)
    {
        await using var scope = _provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().RemoveWorkAsync(work, deleteFiles: false);
        Assert.True(result.IsSuccess);
    }

    /// <summary>Straight from the table: a removed work is hidden from every query.</summary>
    private async Task<IReadOnlyList<ExternalId>> StoredIdsAsync(WorkId work)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().ExternalIdentifiers
            .Where(e => e.WorkId == work.Value)
            .Select(e => new ExternalId(e.Provider, e.Value))
            .ToListAsync();
    }

    private async Task<WorkId> AddMovieAsync(string title, params ExternalId[] ids)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync(title, 2016, ids)).Value;
    }

    private async Task EnrichAsync(WorkId work, Guid snapshotId, params ExternalId[] ids) =>
        await EnrichAsync(work, snapshotId, ids, title: "Arrival");

    private async Task EnrichAsync(WorkId work, Guid snapshotId, ExternalId id, string title) =>
        await EnrichAsync(work, snapshotId, [id], title);

    private async Task EnrichAsync(WorkId work, Guid snapshotId, IReadOnlyList<ExternalId> ids, string title)
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AttachMetadataSnapshotAsync(
            work.Value, snapshotId, title, "en", 2016, 116, null, null, externalIds: ids);
    }

    private async Task<WorkSummary> WorkAsync(WorkId work)
    {
        await using var scope = _provider.CreateAsyncScope();
        var summary = await scope.ServiceProvider.GetRequiredService<ICatalogQuery>().GetByIdAsync(work);
        Assert.NotNull(summary);
        return summary;
    }

    private async Task<IReadOnlyList<ExternalId>> ExternalIdsAsync(WorkId work) => (await WorkAsync(work)).ExternalIds;
}
