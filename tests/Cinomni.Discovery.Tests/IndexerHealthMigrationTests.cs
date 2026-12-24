using Cinomni.Discovery.Persistence;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Discovery.Tests;

/// <summary>
/// The columns that record how an indexer answers, added over a database that already has indexers: the
/// row keeps everything it had, starts out well with nothing to wait for, and applying the migration
/// twice changes nothing.
/// </summary>
public sealed class IndexerHealthMigrationTests : IAsyncLifetime
{
    private const string PreviousMigration = "20260924232434_AddIndexerCatalogSources";

    private readonly Guid _indexerId = Uuid7.New();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await DiscoveryTestHost.CreateAsync(
            "cinomni_test_discovery_health_migration",
            discoveryMigrationTarget: PreviousMigration);

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task An_indexer_that_was_there_before_starts_out_well()
    {
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>().Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO discovery.indexers
                     (id, name, protocol, base_url, priority, enabled, supports_movie_search, supports_tv_search,
                      prefer_magnet, limits_unit, use_flare_solverr, created_at)
                 VALUES ({_indexerId}, {"Before"}, {"Torznab"}, {"https://indexer.example/"}, {7}, {true}, {true}, {true},
                         {false}, {"Day"}, {false}, {DateTimeOffset.UtcNow})
                 """);
        }

        await MigrateAsync();
        await MigrateAsync(); // applied again, as a second start would

        await using var read = _provider.CreateAsyncScope();
        var indexer = await read.ServiceProvider.GetRequiredService<DiscoveryDbContext>().Indexers
            .AsNoTracking().SingleAsync(i => i.Id == _indexerId);
        Assert.Equal("Before", indexer.Name);
        Assert.Equal(7, indexer.Priority);
        Assert.Equal(0, indexer.ConsecutiveFailures);
        Assert.Null(indexer.NextAttemptAt);
        Assert.Null(indexer.LastFailureAt);
        Assert.Null(indexer.LastFailureCode);
        Assert.Null(indexer.LastSuccessAt);
    }

    private async Task MigrateAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>().GetService<IMigrator>().MigrateAsync();
    }
}
