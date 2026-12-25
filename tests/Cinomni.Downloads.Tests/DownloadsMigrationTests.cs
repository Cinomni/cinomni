using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The upgrade of an installation that already has downloads: rows written before a failure had a class
/// stay readable, and a finished one stops showing the speed of its last second.
/// </summary>
public sealed class DownloadsMigrationTests
{
    [Fact]
    public async Task The_upgrade_keeps_the_downloads_there_are_and_clears_the_speed_of_finished_ones()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOperations(DownloadsTestHost.ConnectionStringFor("cinomni_test_downloads_failure_migration"));
        services.AddDownloadsModule();
        services.AddSingleton(new SidecarOptions { StagingPath = "/data/test-downloads" });
        services.AddSingleton<ITorrentEngine>(new FakeTorrentEngine());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        await operations.Database.EnsureDeletedAsync();
        await operations.Database.MigrateAsync();
        var downloads = scope.ServiceProvider.GetRequiredService<DownloadsDbContext>();

        // Arrange — the version before, with one download of each kind.
        await downloads.GetService<IMigrator>().MigrateAsync("20261028143218_AddDownloadProtocol");
        var failed = await InsertAsync(downloads, "Error", 900, 90);
        var seeding = await InsertAsync(downloads, "Seeding", 900, 90);
        var running = await InsertAsync(downloads, "Downloading", 900, 90);

        // Act — the upgrade, and a second start.
        await downloads.Database.MigrateAsync();
        await downloads.Database.MigrateAsync();

        // Assert
        var rows = await downloads.Tasks.AsNoTracking().ToDictionaryAsync(t => t.Id, t => (t.DownloadRate, t.UploadRate));
        Assert.Equal((0, 0), rows[failed]);
        Assert.Equal((0, 90), rows[seeding]);
        Assert.Equal((900, 90), rows[running]);

        var detail = await scope.ServiceProvider.GetRequiredService<IDownloadQuery>().GetAsync(new DownloadTaskId(failed));
        Assert.Equal(new Failure("gone", FailureClass.Release, DownloadFailureCodes.EngineError), detail!.Task.Failure);
    }

    private static async Task<Guid> InsertAsync(DownloadsDbContext downloads, string state, long down, long up)
    {
        var id = Guid.NewGuid();
        await downloads.Database.ExecuteSqlAsync($"""
            INSERT INTO downloads.download_tasks
                (id, intent_id, attempt_id, work_id, target_id, release_guid, download_url, save_path, name, state,
                 progress, download_rate, upload_rate, num_peers, num_seeds, all_time_upload, all_time_download,
                 seeding_seconds, last_error, checkpoint_seq, seeding_policy_json, best_progress, created_at, updated_at)
            VALUES
                ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'g', 'magnet:g',
                 '/data/test-downloads', 'Film', {state}, 0.5, {down}, {up}, 1, 1, 0, 0, 0, 'gone', 0, jsonb_build_object(), 0.5,
                 now(), now())
            """);
        return id;
    }
}
