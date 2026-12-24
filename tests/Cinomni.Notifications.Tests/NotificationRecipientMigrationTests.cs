using Cinomni.Notifications.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Notifications.Tests;

/// <summary>Notifications written before they could be addressed to one account stay household notifications.</summary>
public sealed class NotificationRecipientMigrationTests
{
    private const string Database = "cinomni_test_notifications_recipient_migration";
    private const string Migration = "AddNotificationRecipient";

    [Fact]
    public async Task Existing_notifications_have_no_recipient()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOperations($"Host=localhost;Port=5442;Database={Database};Username=cinomni;Password=cinomni_dev");
        services.AddNotificationsModule();
        await using var provider = services.BuildServiceProvider();
        var id = Guid.Parse("00000000-0000-7000-8000-0000000000d1");

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();

            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var migrations = db.Database.GetMigrations().ToList();
            var index = migrations.FindIndex(m => m.EndsWith($"_{Migration}", StringComparison.Ordinal));
            Assert.True(index > 0, "the migration under test was not found");
            await db.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);

            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO notifications.notifications (id, dedup_key, type, severity, title, body, admin_only, created_at)
                VALUES ({id}, 'old-1', 'media-available', 'Success', 'Ready', 'It is ready.', false, now());
                """);

            await db.Database.MigrateAsync();
        }

        await using var check = provider.CreateAsyncScope();
        var stored = await check.ServiceProvider.GetRequiredService<NotificationsDbContext>().Notifications
            .AsNoTracking().SingleAsync(n => n.Id == id);
        Assert.Null(stored.RecipientUserId);
        Assert.False(stored.AdminOnly);
    }
}
