using System.Collections.Concurrent;
using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// What an administrator can do to a goal, against a real PostgreSQL: call off the attempt in progress,
/// choose another release whatever the goal is doing, and be told why a goal cannot take one.
/// </summary>
public sealed class GoalActionTests : IAsyncLifetime
{
    private readonly ConcurrentBag<AcquisitionAttemptFailed> _attemptFailed = [];
    private readonly MutableClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await AcquisitionTestHost.CreateAsync("cinomni_test_acquisition_actions", services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(_attemptFailed);
            services.AddScoped<IEventHandler<AcquisitionAttemptFailed>, Recorder>();
        });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task Calling_off_an_attempt_frees_the_goal_without_holding_the_release_against_it()
    {
        var (intentId, _) = await DownloadingGoalAsync();

        var result = await WithAsync<IAcquisitionCommands, Result<AcquisitionIntentSummary>>(c => c.CancelAttemptAsync(intentId));
        await DrainOutboxAsync();

        Assert.True(result.IsSuccess);
        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(0, goal.AttemptCount); // a person's decision is not the release's fault
        Assert.Equal(FailureClass.Manual, goal.LastFailure!.Class);
        Assert.Equal(AcquisitionFailureCodes.CancelledByPerson, goal.LastFailure.Code);
        Assert.NotNull(goal.NextActionAt);

        var failed = Assert.Single(_attemptFailed);
        Assert.Equal(nameof(FailureClass.Manual), failed.FailureClass);
        Assert.Equal(AcquisitionFailureCodes.CancelledByPerson, failed.Code);
    }

    [Fact]
    public async Task Calling_off_an_attempt_and_refusing_the_release_spends_it()
    {
        var (intentId, _) = await DownloadingGoalAsync();

        await WithAsync<IAcquisitionCommands, Result<AcquisitionIntentSummary>>(c => c.CancelAttemptAsync(intentId, excludeRelease: true));
        await DrainOutboxAsync();

        Assert.Equal(1, (await GetAsync(intentId)).AttemptCount);
        Assert.Equal(nameof(FailureClass.Release), Assert.Single(_attemptFailed).FailureClass);
    }

    [Fact]
    public async Task A_goal_with_nothing_in_progress_has_nothing_to_cancel_and_an_unknown_one_is_not_found()
    {
        var (intentId, _) = await DownloadingGoalAsync();
        await WithAsync<IAcquisitionCommands, Result<AcquisitionIntentSummary>>(c => c.CancelAttemptAsync(intentId));

        var again = await WithAsync<IAcquisitionCommands, Result<AcquisitionIntentSummary>>(c => c.CancelAttemptAsync(intentId));
        var unknown = await WithAsync<IAcquisitionCommands, Result<AcquisitionIntentSummary>>(c => c.CancelAttemptAsync(Uuid7.New()));

        Assert.Equal(AcquisitionErrors.NoAttemptInProgress, again.Error.Code);
        Assert.Equal(AcquisitionErrors.IntentNotFound, unknown.Error.Code);
    }

    [Fact]
    public async Task Choosing_a_release_over_a_busy_goal_lets_the_attempt_go_and_takes_the_new_one()
    {
        var targetId = Uuid7.New();
        var (intentId, _) = await DownloadingGoalAsync(targetId);

        var clear = await WithAsync<IGoalChoice, Result>(c => c.ClearTheWayAsync(targetId));
        await WithAsync<IAcquisitionCommands, bool>(async c =>
        {
            await c.SelectCandidateAsync(Uuid7.New(), targetId, "chosen", "magnet:chosen", chosenByHand: true);
            return true;
        });

        Assert.True(clear.IsSuccess);
        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Downloading, goal.State);
        Assert.Equal("chosen", goal.SelectedReleaseGuid);
        var detail = await WithAsync<IAcquisitionQuery, AcquisitionIntentDetail?>(q => q.GetAsync(intentId));
        Assert.Equal(2, detail!.Attempts.Count);
        Assert.Equal(AttemptState.FailedDownload, detail.Attempts.Single(a => a.Ordinal == 1).State);
    }

    [Fact]
    public async Task Choosing_a_release_for_an_exhausted_goal_reopens_it()
    {
        var targetId = Uuid7.New();
        var (intentId, _) = await DownloadingGoalAsync(targetId);
        for (var ordinal = 1; ordinal <= 5; ordinal++)
        {
            var current = (await WithAsync<IAcquisitionQuery, AcquisitionIntentDetail?>(q => q.GetAsync(intentId)))!
                .Attempts.Single(a => a.Ordinal == ordinal).Id.Value;
            await WithAsync<IAcquisitionCommands, bool>(async c =>
            {
                await c.MarkDownloadFailedAsync(intentId, "dead", attemptId: current);
                if (ordinal < 5)
                {
                    await c.SelectCandidateAsync(Uuid7.New(), targetId, $"g{ordinal + 1}", $"magnet:g{ordinal + 1}", chosenByHand: true);
                }

                return true;
            });
        }

        Assert.Equal(IntentState.Exhausted, (await GetAsync(intentId)).State);

        var clear = await WithAsync<IGoalChoice, Result>(c => c.ClearTheWayAsync(targetId));

        Assert.True(clear.IsSuccess);
        Assert.Equal(IntentState.Searching, (await GetAsync(intentId)).State);
    }

    [Fact]
    public async Task A_goal_that_cannot_take_a_release_says_why()
    {
        var unknown = await WithAsync<IGoalChoice, Result>(c => c.ClearTheWayAsync(Uuid7.New()));
        Assert.Equal(AcquisitionErrors.CannotTakeRelease, unknown.Error.Code);

        var workId = Uuid7.New();
        var targetId = Uuid7.New();
        await WithAsync<IAcquisitionCommands, AcquisitionIntentId>(c => c.CreateIntentAsync(targetId, workId, "All"));
        await WithAsync<IAcquisitionCommands, bool>(async c =>
        {
            await c.CancelWorkGoalsAsync(workId, deleteFiles: false);
            return true;
        });

        var removed = await WithAsync<IGoalChoice, Result>(c => c.ClearTheWayAsync(targetId));
        Assert.Equal(AcquisitionErrors.CannotTakeRelease, removed.Error.Code);
        Assert.Contains("removed", removed.Error.Message, StringComparison.Ordinal);
    }

    private async Task<(Guid IntentId, Guid AttemptId)> DownloadingGoalAsync(Guid? target = null)
    {
        var targetId = target ?? Uuid7.New();
        var intentId = (await WithAsync<IAcquisitionCommands, AcquisitionIntentId>(c => c.CreateIntentAsync(targetId, Uuid7.New(), "All"))).Value;
        await WithAsync<IAcquisitionCommands, bool>(async c =>
        {
            await c.SelectCandidateAsync(Uuid7.New(), targetId, "g1", "magnet:g1");
            return true;
        });
        var detail = await WithAsync<IAcquisitionQuery, AcquisitionIntentDetail?>(q => q.GetAsync(intentId));
        return (intentId, Assert.Single(detail!.Attempts).Id.Value);
    }

    private async Task<AcquisitionIntentSummary> GetAsync(Guid intentId) =>
        (await WithAsync<IAcquisitionQuery, AcquisitionIntentDetail?>(q => q.GetAsync(intentId)))!.Intent;

    private async Task<TResult> WithAsync<TService, TResult>(Func<TService, Task<TResult>> act)
        where TService : notnull
    {
        await using var scope = _provider.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private async Task DrainOutboxAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
        while (await relay.ProcessBatchAsync() > 0)
        {
        }
    }

    private sealed class Recorder(ConcurrentBag<AcquisitionAttemptFailed> bag) : IEventHandler<AcquisitionAttemptFailed>
    {
        public Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default)
        {
            bag.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
