using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Cinomni.Requests.Contracts;
using Cinomni.Requests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Requests.Tests;

/// <summary>
/// The request version token is PostgreSQL's own row version, so the migration adds nothing; this proves a
/// request written before it can still be decided, and that a second writer holding an older copy of it is
/// refused rather than overwriting the decision.
/// </summary>
public sealed class RequestVersionMigrationTests
{
    private const string Database = "cinomni_test_requests_version_migration";
    private const string Migration = "AddRequestVersionToken";

    [Fact]
    public async Task A_request_written_before_the_token_is_decided_once()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOperations($"Host=localhost;Port=5442;Database={Database};Username=cinomni;Password=cinomni_dev");
        services.AddRequestsModule();
        await using var provider = services.BuildServiceProvider();
        var id = Guid.Parse("00000000-0000-7000-8000-0000000000c1");

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();

            var db = scope.ServiceProvider.GetRequiredService<RequestsDbContext>();
            var migrations = db.Database.GetMigrations().ToList();
            var index = migrations.FindIndex(m => m.EndsWith($"_{Migration}", StringComparison.Ordinal));
            Assert.True(index > 0, "the migration under test was not found");
            await db.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);

            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO requests.media_requests
                    (id, title, provider, external_id, kind, status, requested_by_user_id, requested_by_username, requested_at)
                VALUES ({id}, 'Old Title', 'tmdb', '1', 'Movie', 'Pending', '00000000-0000-7000-8000-0000000000a1', 'alice', now());
                """);

            await db.Database.MigrateAsync();
        }

        // Two writers read it pending; the second save is refused, not applied over the first.
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var a = first.ServiceProvider.GetRequiredService<RequestsDbContext>();
        var b = second.ServiceProvider.GetRequiredService<RequestsDbContext>();
        var copyA = await a.MediaRequests.SingleAsync(r => r.Id == id);
        var copyB = await b.MediaRequests.SingleAsync(r => r.Id == id);

        Assert.True(copyA.Approve(Guid.NewGuid(), DateTimeOffset.UtcNow));
        await a.SaveChangesAsync();
        Assert.True(copyB.Reject(Guid.NewGuid(), "no", DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync());

        await using var check = provider.CreateAsyncScope();
        var stored = await check.ServiceProvider.GetRequiredService<RequestsDbContext>().MediaRequests
            .AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(MediaRequestStatus.Approved, stored.Status);
    }
}
