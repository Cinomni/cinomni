using Cinomni.Identity.Application;
using Cinomni.Identity.Persistence;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Identity.Tests;

/// <summary>
/// The migration that adds the forced password change, the recovery notice and the session label, run over
/// accounts and sign-ins an earlier version wrote: nobody is suddenly made to change their password, an
/// old session still works and lists under a neutral name.
/// </summary>
public sealed class AccountRecoveryMigrationTests
{
    private const string Database = "cinomni_test_identity_recovery_migration";
    private const string Migration = "AddAccountRecoveryAndSessionLabels";

    [Fact]
    public async Task Accounts_and_sessions_written_before_the_migration_keep_working()
    {
        await using var provider = await IdentityTestHost.CreateAsync(Database, migrate: false);
        var userId = Guid.Parse("00000000-0000-7000-8000-0000000000a1");
        var sessionId = Guid.Parse("00000000-0000-7000-8000-0000000000b1");
        var tokenHash = new string('a', 64);

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();

            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var migrations = db.Database.GetMigrations().ToList();
            var index = migrations.FindIndex(m => m.EndsWith($"_{Migration}", StringComparison.Ordinal));
            Assert.True(index > 0, "the migration under test was not found");
            await db.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);

            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO identity.users
                    (id, username, password_hash, role, can_request, requests_auto_approved, is_disabled, totp_confirm_attempts, created_at)
                VALUES ({userId}, 'old-member', 'not-a-real-hash', 'Member', true, false, false, 0, '2026-01-02 03:04:05+00');
                INSERT INTO identity.sessions (id, user_id, token_hash, created_at, expires_at, last_activity_at)
                VALUES ({sessionId}, {userId}, {tokenHash}, now() - interval '1 day', now() + interval '29 days', now() - interval '1 hour');
                """);

            await db.Database.MigrateAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            Assert.False(user.MustChangePassword);
            Assert.Null(user.RecoveryNotice);
            Assert.Null(user.RecoveryNoticeAt);
            Assert.True(user.CanRequest);

            var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            Assert.Null(session.Label);
            Assert.Null(session.RevokedAt);
        }
    }
}
