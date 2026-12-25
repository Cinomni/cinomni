using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// The upgrade of an installation that already has goals: one that had failed still says why, and blames
/// the release as it did when it was written, and one that was in the middle of something goes on.
/// </summary>
public sealed class GoalMigrationTests
{
    [Fact]
    public async Task The_upgrade_keeps_the_goals_there_are_and_what_went_wrong_with_them()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOperations(AcquisitionTestHost.ConnectionStringFor("cinomni_test_acquisition_failure_migration"));
        services.AddAcquisitionModule();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        await operations.Database.EnsureDeletedAsync();
        await operations.Database.MigrateAsync();
        var goals = scope.ServiceProvider.GetRequiredService<AcquisitionDbContext>();

        // Arrange — the version before, with a goal between two attempts and one in its first.
        await goals.GetService<IMigrator>().MigrateAsync("20260923210903_RecordAttemptRelease");
        var failed = await InsertAsync(goals, "Searching", attempts: 1, failure: "dead torrent", attemptState: "FailedDownload");
        var running = await InsertAsync(goals, "Downloading", attempts: 0, failure: null, attemptState: "Downloading");

        // Act — the upgrade, and a second start.
        await goals.Database.MigrateAsync();
        await goals.Database.MigrateAsync();

        // Assert
        var query = scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>();
        var afterFailing = (await query.GetAsync(failed))!;
        Assert.Equal("dead torrent", afterFailing.Intent.LastFailure!.Reason);
        Assert.Equal(FailureClass.Release, afterFailing.Intent.LastFailure.Class);
        Assert.Null(afterFailing.Intent.LastFailure.Code);
        Assert.Equal(1, afterFailing.Intent.AttemptCount);
        Assert.Equal((GoalAction.Search, null), (afterFailing.Intent.NextAction, afterFailing.Intent.NextActionAt));

        // And the one in progress takes the next report as it would have before.
        Assert.Equal(GoalAction.WaitForDownload, (await query.GetAsync(running))!.Intent.NextAction);
        await scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>().MarkDownloadCompletedAsync(running);
        Assert.Equal(IntentState.Importing, (await query.GetAsync(running))!.Intent.State);
    }

    private static async Task<Guid> InsertAsync(
        AcquisitionDbContext goals, string state, int attempts, string? failure, string attemptState)
    {
        var id = Guid.NewGuid();
        await goals.Database.ExecuteSqlAsync($"""
            INSERT INTO acquisition.acquisition_intents
                (id, target_id, work_id, mode, state, attempt_count, max_attempts, last_failure_reason, created_at, updated_at)
            VALUES ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'All', {state}, {attempts}, 5, {failure}, now(), now())
            """);
        await goals.Database.ExecuteSqlAsync($"""
            INSERT INTO acquisition.acquisition_attempts
                (id, intent_id, ordinal, evaluation_id, release_guid, download_url, state, started_at, failure_reason)
            VALUES ({Guid.NewGuid()}, {id}, 1, {Guid.NewGuid()}, 'g', 'magnet:g', {attemptState}, now(), {failure})
            """);
        return id;
    }
}
