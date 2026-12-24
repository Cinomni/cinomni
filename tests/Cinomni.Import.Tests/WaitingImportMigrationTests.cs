using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// The upgrade of an installation that already has imports: what was written before a failure had a class
/// stays readable, and a job that had been left behind is picked up without being asked.
/// </summary>
public sealed class WaitingImportMigrationTests
{
    [Fact]
    public async Task The_upgrade_keeps_every_import_and_picks_up_the_ones_that_had_been_left_behind()
    {
        await using var scenario = await ImportScenario.CreateAsync("cinomni_test_import_waiting_migration");
        var stranded = Uuid7.New();
        var failed = Uuid7.New();
        await scenario.InScopeAsync(async services =>
        {
            var imports = services.GetRequiredService<ImportDbContext>();

            // Arrange — the version before, with an import that waited for a mount and one that had ended.
            await imports.GetService<IMigrator>().MigrateAsync("20261224022649_AddLibraryFolders");
            await InsertAsync(imports, stranded, "Pending", null);
            await InsertAsync(imports, failed, "Unmatched", "no file passed the video filters");

            // Act — the upgrade, and a second start.
            await imports.Database.MigrateAsync();
            await imports.Database.MigrateAsync();
        });
        var contentPath = $"{ImportScenario.StagingRoot}/{stranded}";
        scenario.Files.SeedContent(contentPath, new ImportFileEntry($"{contentPath}/Film.2020.mkv", ImportScenario.FileSize));

        // Assert — the old failure reads as the release's, which is what every failure was.
        var detail = await scenario.InScopeAsync(services =>
            services.GetRequiredService<IImportQuery>().GetAsync(new ImportJobId(failed)));
        Assert.Equal(new Failure("no file passed the video filters", FailureClass.Release), detail!.Job.Failure);
        Assert.Contains(ImportAction.Retry, detail.Job.Actions);

        // The stranded one has no time of its own yet, which counts as due.
        await scenario.RunScheduledRoundAsync();
        var picked = await scenario.InScopeAsync(services =>
            services.GetRequiredService<ImportDbContext>().Jobs.AsNoTracking().SingleAsync(j => j.Id == stranded));
        Assert.Equal(ImportJobState.Registered, picked.State);
    }

    private static Task InsertAsync(ImportDbContext imports, Guid id, string state, string? reason) =>
        imports.Database.ExecuteSqlAsync($"""
            INSERT INTO import.import_jobs
                (id, download_task_id, intent_id, attempt_id, work_id, target_id, state, source_path,
                 matched_file_size, reason, recovery_attempts, created_at, updated_at)
            VALUES
                ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, {state},
                 {ImportScenario.StagingRoot + "/" + id}, 0, {reason}, 0, now(), now())
            """);
}
