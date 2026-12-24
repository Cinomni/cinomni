using Cinomni.Discovery.Application;
using Cinomni.Discovery.Contracts;
using Cinomni.Discovery.Indexers;
using Cinomni.Discovery.Persistence;
using Cinomni.Search.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Discovery.Tests;

/// <summary>
/// An indexer that is down is left alone and then asked again, a search says when nobody could answer, and
/// none of it costs a call per search: a day's outage is a handful of requests, not hundreds.
/// </summary>
public sealed class IndexerHealthTests : IAsyncLifetime
{
    private readonly Outage _outage = new();
    private readonly Clock _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _provider = await DiscoveryTestHost.CreateAsync("cinomni_test_discovery_health", services =>
        {
            services.AddSingleton(_outage);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IIndexerClient, OutageClient>();
        });
        await using var scope = _provider.CreateAsyncScope();
        var admin = scope.ServiceProvider.GetRequiredService<IIndexerAdministration>();
        Assert.True((await admin.AddIndexerAsync("Alpha", IndexerProtocol.Torznab, "https://alpha.example/torznab", 1)).IsSuccess);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_failing_indexer_is_left_alone_while_it_waits_and_the_search_says_so()
    {
        _outage.Down = true;

        var first = await SearchAsync();
        Assert.Equal(IndexerSearchStatus.Failed, Assert.Single(first.Indexers!).Status);
        Assert.True(first.NoIndexerAnswered);
        Assert.Equal(1, _outage.Calls);

        // Searches keep coming during the wait. None of them reaches the indexer.
        for (var i = 0; i < 20; i++)
        {
            var during = await SearchAsync();
            Assert.Equal(IndexerSearchStatus.BackingOff, Assert.Single(during.Indexers!).Status);
            Assert.True(during.NoIndexerAnswered);
        }

        Assert.Equal(1, _outage.Calls);
        var health = await HealthAsync();
        Assert.Equal(1, health.ConsecutiveFailures);
        Assert.Equal(_clock.GetUtcNow() + IndexerBackoff.First, health.NextAttemptAt);
        Assert.False(string.IsNullOrEmpty(health.LastFailureCode));
    }

    [Fact]
    public async Task A_day_of_outage_costs_a_handful_of_calls_and_is_reported_degraded()
    {
        _outage.Down = true;
        for (var minute = 0; minute < 24 * 60; minute++)
        {
            await SearchAsync();
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.InRange(_outage.Calls, 5, 12); // 5 min, 10, 20, 40, 80, 160, 320 then the 6 h ceiling
        Assert.True((await HealthAsync()).Degraded);
    }

    [Fact]
    public async Task An_answer_ends_the_trouble_of_a_degraded_indexer()
    {
        _outage.Down = true;
        for (var i = 0; i < IndexerBackoff.DegradedAfter; i++)
        {
            await SearchAsync();
            _clock.Advance(IndexerBackoff.Longest);
        }

        _outage.Down = false;
        var recovered = await SearchAsync();
        await SearchAsync();

        Assert.False(recovered.NoIndexerAnswered);
        var health = await HealthAsync();
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.Null(health.NextAttemptAt);
        Assert.NotNull(health.LastSuccessAt);
        Assert.False(health.Degraded);
    }

    [Fact]
    public async Task A_manual_test_lets_searches_ask_again_at_once()
    {
        _outage.Down = true;
        await SearchAsync();
        Assert.Equal(IndexerSearchStatus.BackingOff, Assert.Single((await SearchAsync()).Indexers!).Status);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
            var id = await db.Indexers.Select(i => i.Id).SingleAsync();
            _ = await scope.ServiceProvider.GetRequiredService<IIndexerAdministration>().TestIndexerAsync(new IndexerId(id));
        }

        Assert.Null((await HealthAsync()).NextAttemptAt);
        var again = await SearchAsync();
        Assert.Equal(IndexerSearchStatus.Failed, Assert.Single(again.Indexers!).Status);
    }

    [Fact]
    public async Task With_no_indexer_at_all_a_search_is_not_a_failure()
    {
        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
            await db.Indexers.ExecuteDeleteAsync();
        }

        var outcome = await SearchAsync();

        Assert.False(outcome.NoIndexerAnswered);
    }

    [Fact]
    public async Task The_failure_that_is_kept_never_quotes_the_address()
    {
        _outage.Down = true;
        await SearchAsync();

        var health = await HealthAsync();

        Assert.DoesNotContain("alpha.example", health.LastFailureCode, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("discovery.", health.LastFailureCode, StringComparison.Ordinal);
    }

    private async Task<SearchOutcome> SearchAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IReleaseSearch>()
            .SearchAsync(new SearchCriterion("Whatever", null, null, null, "Movie"));
    }

    private async Task<IndexerHealth> HealthAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var indexers = await scope.ServiceProvider.GetRequiredService<IIndexerAdministration>().ListIndexersAsync();
        return Assert.Single(indexers).Health!;
    }

    private sealed class Outage
    {
        private int _calls;

        public volatile bool Down;

        public int Calls => _calls;

        public void Count() => Interlocked.Increment(ref _calls);
    }

    private sealed class OutageClient(Outage outage) : IIndexerClient
    {
        public Task<IReadOnlyList<ReleaseCandidate>> SearchAsync(
            IndexerSummary indexer, IndexerCredential? credential, string? definitionContent, SearchCriterion criterion,
            CancellationToken cancellationToken = default)
        {
            outage.Count();
            return outage.Down
                ? throw new HttpRequestException("https://alpha.example/torznab?apikey=secret refused")
                : Task.FromResult<IReadOnlyList<ReleaseCandidate>>([]);
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
