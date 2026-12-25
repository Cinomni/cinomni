using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// There is a finished goal for everything a library ever acquired. Saying how many there are passes over each of them
/// once; showing the newest must not pass over them again. This counts the rows PostgreSQL took from the table to
/// answer a page.
/// </summary>
public sealed class FinishedGoalsReadTests : IAsyncLifetime
{
    private const int Goals = 5_000;
    private const int PageSize = 50;

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await AcquisitionTestHost.CreateAsync("cinomni_test_acquisition_finished", _ => { });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task Showing_the_newest_finished_goals_reads_only_those_besides_counting_them()
    {
        await using var scope = _provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AcquisitionDbContext>();
        await dbContext.Database.OpenConnectionAsync();
        await SeedAsync(dbContext);
        // A count answered from an index alone takes nothing from the table, and the planner may choose either way. Ruling
        // that out makes the count cost the same in every run, so what is left is what showing the page cost.
        await dbContext.Database.ExecuteSqlRawAsync("SET enable_indexonlyscan = off");
        var before = await RowsTakenAsync(dbContext);

        var page = await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>()
            .PageAsync([IntentState.Available, IntentState.Cancelled], 0, PageSize);

        var taken = await RowsTakenAsync(dbContext) - before;
        Assert.Equal(Goals, page.Total);
        Assert.Equal(PageSize, page.Items.Count);
        Assert.Equal(Goals + PageSize, taken);
        var newest = await dbContext.Intents.OrderByDescending(goal => goal.CreatedAt).Select(goal => goal.Id).Take(PageSize).ToListAsync();
        Assert.Equal(newest, page.Items.Select(goal => goal.Id.Value));
    }

    private static async Task SeedAsync(AcquisitionDbContext dbContext)
    {
        await dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO acquisition.acquisition_intents
                (id, target_id, work_id, mode, state, attempt_count, max_attempts, created_at, updated_at)
            SELECT gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'All',
                   CASE WHEN n % 50 = 0 THEN 'Cancelled' ELSE 'Available' END, 1, 5,
                   timestamptz '2026-01-01 00:00:00+00' + n * interval '1 minute', now()
            FROM generate_series(1, {0}) AS n
            """,
            Goals);
        // As autovacuum leaves the table: the planner knows its size.
        await dbContext.Database.ExecuteSqlRawAsync("VACUUM ANALYZE acquisition.acquisition_intents");
    }

    private static async Task<long> RowsTakenAsync(AcquisitionDbContext dbContext)
    {
        // The session publishes its counters when the command that asks for it has ended, so reading them is another command.
        await dbContext.Database.ExecuteSqlRawAsync("SELECT pg_stat_force_next_flush()");
        return await dbContext.Database
            .SqlQueryRaw<long>(
                """
                SELECT seq_tup_read + idx_tup_fetch AS "Value" FROM pg_stat_user_tables
                WHERE schemaname = 'acquisition' AND relname = 'acquisition_intents'
                """)
            .SingleAsync();
    }
}
