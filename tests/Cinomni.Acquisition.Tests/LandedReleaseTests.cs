using System.Collections.Concurrent;
using Cinomni.Acquisition.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// Which releases count as imported for a unit. A release passed over for having been imported has to have
/// landed: a goal can be met by another one, and a release can land after its goal gave it up.
/// </summary>
public sealed class LandedReleaseTests : IAsyncLifetime
{
    private readonly ConcurrentBag<AcquisitionSucceeded> _succeeded = [];
    private readonly Guid _workId = Uuid7.New();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await AcquisitionTestHost.CreateAsync("cinomni_test_acquisition_landed", services =>
        {
            services.AddSingleton(_succeeded);
            services.AddScoped<IEventHandler<AcquisitionSucceeded>, SucceededSink>();
        });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_release_that_never_landed_is_not_imported_when_a_pack_meets_its_goal()
    {
        // The episode's own release is downloaded and its import still waits when the season's pack lands.
        var episode = Uuid7.New();
        var single = await ImportingGoalAsync("good-single", [episode], episode);
        var season = await ImportingGoalAsync("poor-pack", [episode, Uuid7.New()], Uuid7.New());

        await ImportCompletedAsync(season, Uuid7.New(), episode);

        Assert.Equal(["poor-pack"], await ImportedAsync(episode));
        var goal = await GoalAsync(single.IntentId);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.Equal(0, goal.Intent.AttemptCount); // the release was not tried in earnest, so it cost nothing
        var attempt = Assert.Single(goal.Attempts);
        Assert.Equal(AttemptState.FailedImport, attempt.State);
        Assert.Equal(AcquisitionFailureCodes.SatisfiedElsewhere, attempt.FailureCode);

        // Import stops the waiting import of the attempt that this names.
        Assert.Equal(single.AttemptId, Assert.Single(_succeeded, e => e.IntentId == single.IntentId).AttemptId);
    }

    [Fact]
    public async Task An_earlier_attempt_that_lands_meets_the_goal_and_the_current_one_does_not_count()
    {
        var film = Uuid7.New();
        var first = await ImportingGoalAsync("first", [film], film);
        await CommandsAsync(c => c.MarkImportFailedAsync(
            first.IntentId, "The disk is full.", FailureClass.Environment, attemptId: first.AttemptId));
        await SelectAsync(first.TargetId, "second", [film]);
        await CommandsAsync(c => c.MarkDownloadCompletedAsync(first.IntentId));

        await ImportCompletedAsync(first, Uuid7.New(), film);

        Assert.Equal(["first"], await ImportedAsync(film));
        var goal = await GoalAsync(first.IntentId);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.Equal([AttemptState.Imported, AttemptState.FailedImport], goal.Attempts.Select(a => a.State));
        Assert.Equal(AcquisitionFailureCodes.SatisfiedElsewhere, goal.Attempts[1].FailureCode);
        Assert.Single(_succeeded);
    }

    [Theory]
    [InlineData(FailureClass.Environment)]
    [InlineData(FailureClass.Manual)]
    public async Task A_release_that_lands_after_its_attempt_was_given_up_is_imported(FailureClass failureClass)
    {
        var film = Uuid7.New();
        var given = await ImportingGoalAsync("late", [film], film);
        await CommandsAsync(c => c.MarkImportFailedAsync(
            given.IntentId, "It waited too long.", failureClass, attemptId: given.AttemptId));
        Assert.Empty(await ImportedAsync(film));

        await ImportCompletedAsync(given, Uuid7.New(), film);
        await ImportCompletedAsync(given, Uuid7.New(), film); // an import can report twice

        Assert.Equal(["late"], await ImportedAsync(film));
        var goal = await GoalAsync(given.IntentId);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        var attempt = Assert.Single(goal.Attempts);
        Assert.Equal(AttemptState.Imported, attempt.State);
        Assert.Null(attempt.FailureCode);
        Assert.Single(_succeeded);
    }

    [Fact]
    public async Task A_release_that_lands_for_a_goal_already_met_is_imported()
    {
        var film = Uuid7.New();
        var own = await ImportingGoalAsync("own", [film], film);
        await CommandsAsync(c => c.MarkUnitsSatisfiedAsync([film], Uuid7.New()));

        await ImportCompletedAsync(own, Uuid7.New(), film);

        Assert.Equal(["own"], await ImportedAsync(film));
        Assert.Equal(AttemptState.Imported, Assert.Single((await GoalAsync(own.IntentId)).Attempts).State);
    }

    // -- driving ---------------------------------------------------------------------------------

    /// <summary>A goal that has downloaded a release for <paramref name="covers"/> and waits for its import.</summary>
    private async Task<Goal> ImportingGoalAsync(string releaseGuid, IReadOnlyList<Guid> covers, Guid unitId)
    {
        var targetId = Uuid7.New();
        var intentId = Guid.Empty;
        await CommandsAsync(async c => intentId = (await c.CreateIntentAsync(targetId, _workId, "All", unitId)).Value);
        await SelectAsync(targetId, releaseGuid, covers);
        await CommandsAsync(c => c.MarkDownloadCompletedAsync(intentId));
        return new Goal(targetId, intentId, Assert.Single((await GoalAsync(intentId)).Attempts).Id.Value);
    }

    private Task SelectAsync(Guid targetId, string releaseGuid, IReadOnlyList<Guid> covers) =>
        CommandsAsync(c => c.SelectCandidateAsync(
            Uuid7.New(), targetId, releaseGuid, $"magnet:{releaseGuid}", covers,
            new AttemptRelease($"Title.Of.{releaseGuid}", "Idx", 1, 0), chosenByHand: true));

    /// <summary>What Import says once the files of an attempt are in the library.</summary>
    private async Task ImportCompletedAsync(Goal goal, Guid assetId, params Guid[] landed)
    {
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEventHandler<ImportCompleted>>().HandleAsync(
                new ImportCompleted(Uuid7.New(), goal.IntentId, goal.AttemptId, assetId, landed));
        }

        await using (var scope = _provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<CommandProcessor>();
            while (await processor.ProcessBatchAsync() > 0)
            {
            }

            var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
            while (await relay.ProcessBatchAsync() > 0)
            {
            }
        }
    }

    private async Task CommandsAsync(Func<IAcquisitionCommands, Task> act)
    {
        await using var scope = _provider.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>());
    }

    private async Task<AcquisitionIntentDetail> GoalAsync(Guid intentId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>().GetAsync(intentId))!;
    }

    private async Task<IReadOnlyList<string>> ImportedAsync(Guid unitId)
    {
        await using var scope = _provider.CreateAsyncScope();
        var imported = await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>().ListImportedReleasesAsync([unitId]);
        return [.. imported.Select(release => release.ReleaseGuid).Order()];
    }

    private sealed record Goal(Guid TargetId, Guid IntentId, Guid AttemptId);

    private sealed class SucceededSink(ConcurrentBag<AcquisitionSucceeded> sink) : IEventHandler<AcquisitionSucceeded>
    {
        public Task HandleAsync(AcquisitionSucceeded domainEvent, CancellationToken cancellationToken = default)
        {
            sink.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
