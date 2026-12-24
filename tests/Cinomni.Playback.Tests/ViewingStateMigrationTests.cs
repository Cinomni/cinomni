using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Playback.Tests;

/// <summary>
/// The migration that adds viewing state, run over progress rows an earlier version wrote: nothing is lost,
/// a finished title keeps the day it was last touched as its finish, a remembered track still applies, and
/// "never chose" stays distinct from "chose off".
/// </summary>
public sealed class ViewingStateMigrationTests
{
    private const string Database = "cinomni_test_playback_viewing_migration";
    private const string Migration = "AddViewingState";

    [Fact]
    public async Task Rows_written_before_the_migration_keep_their_meaning()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOperations(PlaybackTestHost.ConnectionStringFor(Database));
        services.AddPlaybackModule();
        await using var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();

            var db = scope.ServiceProvider.GetRequiredService<PlaybackDbContext>();
            var migrations = db.Database.GetMigrations().ToList();
            var index = migrations.FindIndex(m => m.EndsWith($"_{Migration}", StringComparison.Ordinal));
            Assert.True(index > 0, "the migration under test was not found");
            await db.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);

            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO playback.playback_progress
                    (user_id, asset_id, work_id, unit_id, position_ticks, duration_ticks, played, play_count, audio_stream_index, subtitle_stream_index, updated_at)
                VALUES
                    ('00000000-0000-7000-8000-0000000000a1', '00000000-0000-7000-8000-0000000000b1', null, null, 950, 1000, true, 1, 2, 3, '2026-01-02 03:04:05+00'),
                    ('00000000-0000-7000-8000-0000000000a1', '00000000-0000-7000-8000-0000000000b2', null, null, 400, 1000, false, 0, 1, null, '2026-02-03 04:05:06+00');
                """);

            await db.Database.MigrateAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var rows = await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().Progress.AsNoTracking()
                .ToDictionaryAsync(p => p.AssetId);
            var finished = rows[Guid.Parse("00000000-0000-7000-8000-0000000000b1")];
            var half = rows[Guid.Parse("00000000-0000-7000-8000-0000000000b2")];

            Assert.True(finished.Played);
            Assert.Equal(1, finished.PlayCount);
            Assert.Equal(finished.UpdatedAt, finished.FinishedAt);
            Assert.Equal((2, 3), (finished.AudioStreamIndex, finished.SubtitleStreamIndex));
            Assert.False(finished.SubtitleChoiceMade);
            Assert.Null(half.FinishedAt);
            Assert.True(half.Resumable);
            Assert.Equal(400, half.PositionTicks);
        }
    }
}
