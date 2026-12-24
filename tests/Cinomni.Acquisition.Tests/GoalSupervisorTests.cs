using System.Collections.Concurrent;
using Cinomni.Acquisition.Application;
using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Messaging;
using Cinomni.Acquisition.Persistence;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// The periodic look at the goals in progress, against a real PostgreSQL: a goal nobody is working on is
/// moved on with a reason, one that somebody is working on is left alone, and a failed goal gets the
/// search it was waiting for exactly once.
/// </summary>
public sealed class GoalSupervisorTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_acquisition_supervisor";

    private readonly WorkInProgress _work = new();
    private readonly Sink _sink = new();

    // Whole seconds, so a time written to PostgreSQL reads back equal.
    private readonly MutableClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() => _provider = await StartAsync(keepDatabase: false);

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_goal_whose_download_vanished_goes_back_to_searching_with_the_reason()
    {
        var (intentId, _) = await DownloadingGoalAsync();

        await SuperviseAsync(times: GoalRetry.UnattendedLimit - 1);
        Assert.Equal(IntentState.Downloading, (await GetAsync(intentId)).State); // the report may still be in the queue

        await SuperviseAsync(times: 1);

        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(AcquisitionFailureCodes.DownloadVanished, goal.LastFailure!.Code);
        Assert.Equal(FailureClass.Environment, goal.LastFailure.Class);
        Assert.Equal(0, goal.AttemptCount); // nobody judged the release, so it does not count
        Assert.Equal(GoalAction.Search, goal.NextAction);
        Assert.Equal(_clock.Now + GoalRetry.FirstOutsideWait, goal.NextActionAt);
    }

    [Theory]
    [InlineData(AttemptDownloadStatus.Working)]
    [InlineData(AttemptDownloadStatus.Waiting)]
    public async Task A_goal_somebody_is_working_on_is_left_alone(AttemptDownloadStatus status)
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();

        // A blip in the middle does not add up with the next one.
        await SuperviseAsync(times: GoalRetry.UnattendedLimit - 1);
        _work.Downloads[attemptId] = new AttemptDownload(attemptId, status, Uuid7.New());
        await SuperviseAsync(times: 1);
        _work.Downloads.Clear();
        await SuperviseAsync(times: GoalRetry.UnattendedLimit - 1);

        Assert.Equal(IntentState.Downloading, (await GetAsync(intentId)).State);
    }

    [Fact]
    public async Task A_failure_that_was_never_reported_is_picked_up_with_its_own_reason()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        _work.Downloads[attemptId] = new AttemptDownload(
            attemptId, AttemptDownloadStatus.Failed, Uuid7.New(),
            new Failure("No progress in 24 hours.", FailureClass.Release, DownloadFailureCodes.Stalled));

        await SuperviseAsync(times: GoalRetry.UnattendedLimit);

        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(DownloadFailureCodes.Stalled, goal.LastFailure!.Code);
        Assert.Equal(1, goal.AttemptCount);
        await DrainOutboxAsync();
        Assert.Equal(nameof(FailureClass.Release), Assert.Single(_sink.AttemptFailed).FailureClass);
    }

    [Fact]
    public async Task A_finished_import_nobody_reported_meets_the_goal()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        var taskId = Uuid7.New();
        _work.Downloads[attemptId] = new AttemptDownload(attemptId, AttemptDownloadStatus.Completed, taskId);
        _work.Imports[taskId] = new DownloadImport(taskId, Uuid7.New(), DownloadImportStatus.Completed, Uuid7.New());

        await SuperviseAsync(times: GoalRetry.UnattendedLimit);

        Assert.Equal(IntentState.Available, (await GetAsync(intentId)).State);
    }

    [Fact]
    public async Task A_parked_import_moves_the_goal_on_and_a_waiting_one_does_not()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        var taskId = Uuid7.New();
        _work.Downloads[attemptId] = new AttemptDownload(attemptId, AttemptDownloadStatus.Completed, taskId);
        _work.Imports[taskId] = new DownloadImport(taskId, Uuid7.New(), DownloadImportStatus.Working, null);

        // The end of the download was never reported either: the goal catches up first, then waits.
        await SuperviseAsync(times: GoalRetry.UnattendedLimit * 3);
        Assert.Equal(IntentState.Importing, (await GetAsync(intentId)).State);

        _work.Imports[taskId] = new DownloadImport(
            taskId, Uuid7.New(), DownloadImportStatus.Failed, null,
            new Failure("The library folder never came back.", FailureClass.Environment, ImportReasons.LibraryUnavailable));
        await SuperviseAsync(times: GoalRetry.UnattendedLimit);

        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(ImportReasons.LibraryUnavailable, goal.LastFailure!.Code);
    }

    [Fact]
    public async Task A_finished_download_nobody_imported_moves_the_goal_on()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        await CommandsAsync(c => c.MarkDownloadCompletedAsync(intentId, attemptId));
        _work.Downloads[attemptId] = new AttemptDownload(attemptId, AttemptDownloadStatus.Completed, Uuid7.New());

        await SuperviseAsync(times: GoalRetry.UnattendedLimit);

        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(AcquisitionFailureCodes.ImportVanished, goal.LastFailure!.Code);
    }

    [Fact]
    public async Task The_count_survives_a_restart_and_a_night_switched_off_does_not_add_to_it()
    {
        var (intentId, _) = await DownloadingGoalAsync();
        await SuperviseAsync(times: GoalRetry.UnattendedLimit - 2);

        await _provider.DisposeAsync();
        _clock.Now += TimeSpan.FromHours(9);
        _provider = await StartAsync(keepDatabase: true);

        await SuperviseAsync(times: 1);
        Assert.Equal(IntentState.Downloading, (await GetAsync(intentId)).State);

        await SuperviseAsync(times: 1);
        Assert.Equal(IntentState.Searching, (await GetAsync(intentId)).State);
    }

    [Fact]
    public async Task The_search_a_failed_goal_waits_for_is_asked_for_once_when_it_is_due()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        await CommandsAsync(c => c.MarkDownloadFailedAsync(
            intentId, "The disk is full.", FailureClass.Environment, DownloadFailureCodes.StorageLow, attemptId));

        await SuperviseAsync(times: 3);
        await DrainOutboxAsync();
        Assert.Empty(_sink.SearchDue);

        _clock.Now += GoalRetry.FirstOutsideWait;
        await SuperviseAsync(times: 3);
        await DrainOutboxAsync();

        var due = Assert.Single(_sink.SearchDue);
        Assert.Equal(intentId, due.IntentId);
        var goal = await GetAsync(intentId);
        Assert.Equal(GoalAction.Search, goal.NextAction);
        Assert.Null(goal.NextActionAt); // from here on, the ordinary sweep
    }

    [Fact]
    public async Task While_it_waits_a_goal_takes_only_what_a_person_chose()
    {
        var targetId = Uuid7.New();
        var (intentId, attemptId) = await DownloadingGoalAsync(targetId);
        await CommandsAsync(c => c.MarkDownloadFailedAsync(
            intentId, "The disk is full.", FailureClass.Environment, DownloadFailureCodes.StorageLow, attemptId));

        await CommandsAsync(c => c.SelectCandidateAsync(Uuid7.New(), targetId, "swept", "magnet:swept"));
        Assert.Equal(IntentState.Searching, (await GetAsync(intentId)).State);

        await CommandsAsync(c => c.SelectCandidateAsync(Uuid7.New(), targetId, "chosen", "magnet:chosen", chosenByHand: true));
        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Downloading, goal.State);
        Assert.Equal("chosen", goal.SelectedReleaseGuid);
    }

    [Fact]
    public async Task Retrying_a_waiting_goal_makes_its_search_due_now()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        await CommandsAsync(c => c.MarkDownloadFailedAsync(
            intentId, "The disk is full.", FailureClass.Environment, DownloadFailureCodes.StorageLow, attemptId));

        await CommandsAsync(c => c.RetryAsync(intentId));
        await SuperviseAsync(times: 1);
        await DrainOutboxAsync();

        Assert.Single(_sink.SearchDue);
    }

    [Fact]
    public async Task A_late_report_about_an_earlier_attempt_does_not_touch_the_current_one()
    {
        var targetId = Uuid7.New();
        var (intentId, first) = await DownloadingGoalAsync(targetId);
        await CommandsAsync(c => c.MarkDownloadFailedAsync(intentId, "dead", attemptId: first));
        await CommandsAsync(c => c.SelectCandidateAsync(Uuid7.New(), targetId, "g2", "magnet:g2"));

        await CommandsAsync(c => c.MarkDownloadFailedAsync(intentId, "dead again", attemptId: first));
        await CommandsAsync(c => c.MarkDownloadCompletedAsync(intentId, first));
        await CommandsAsync(c => c.MarkImportFailedAsync(intentId, "nothing there", attemptId: first));

        var goal = await GetAsync(intentId);
        Assert.Equal(IntentState.Downloading, goal.State);
        Assert.Equal(2, goal.AttemptCount);
    }

    [Fact]
    public async Task An_import_that_finishes_after_the_goal_gave_the_attempt_up_still_meets_it()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        await CommandsAsync(c => c.MarkDownloadFailedAsync(
            intentId, "lost sight of it", FailureClass.Environment, AcquisitionFailureCodes.DownloadVanished, attemptId));

        await CommandsAsync(c => c.MarkImportedAsync(intentId, attemptId, Uuid7.New()));
        await CommandsAsync(c => c.MarkImportedAsync(intentId, attemptId, Uuid7.New())); // delivered twice
        await DrainOutboxAsync();

        Assert.Equal(IntentState.Available, (await GetAsync(intentId)).State);
        Assert.Single(_sink.Succeeded);
    }

    [Fact]
    public async Task Every_report_delivered_twice_changes_a_goal_once()
    {
        var (intentId, attemptId) = await DownloadingGoalAsync();
        var failed = new DownloadFailed(
            Uuid7.New(), intentId, attemptId, "The disk is full.", nameof(FailureClass.Environment), DownloadFailureCodes.StorageLow);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetRequiredService<IEventHandler<DownloadFailed>>();
            await handler.HandleAsync(failed);
            await handler.HandleAsync(failed);

            // And once more past the queue's own deduplication, as after its record was purged.
            var command = new MarkDownloadFailedCommand(
                intentId, failed.Reason, failed.FailureClass, failed.Code, attemptId);
            var queue = scope.ServiceProvider.GetRequiredService<ICommandQueue>();
            await queue.EnqueueAsync(command, "again-1");
            await queue.EnqueueAsync(command, "again-2");
        }

        await DrainCommandsAsync();
        await DrainOutboxAsync();

        var goal = await GetAsync(intentId);
        Assert.Equal(1, goal.OutsideFailures);
        Assert.Single(_sink.AttemptFailed);
    }

    [Fact]
    public async Task Goals_that_failed_before_the_upgrade_are_read_and_carry_on()
    {
        // A row as the previous version left it: a failure with a reason and nothing else.
        var (intentId, _) = await DownloadingGoalAsync();
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AcquisitionDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE acquisition.acquisition_intents SET state = 'Exhausted', last_failure_reason = 'dead' WHERE id = {intentId}");
        }

        var goal = await GetAsync(intentId);
        Assert.Equal(FailureClass.Release, goal.LastFailure!.Class);
        Assert.Null(goal.LastFailure.At);

        await SuperviseAsync(times: GoalRetry.UnattendedLimit + 1);
        Assert.Equal(IntentState.Exhausted, (await GetAsync(intentId)).State);

        Assert.True((await CommandsAsync(c => c.RetryAsync(intentId))).IsSuccess);
        Assert.Equal(IntentState.Searching, (await GetAsync(intentId)).State);
    }

    // -- driving ---------------------------------------------------------------------------------

    private Task<ServiceProvider> StartAsync(bool keepDatabase) =>
        AcquisitionTestHost.CreateAsync(Database, services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(_sink);
            services.AddSingleton<IDownloadQuery>(_work);
            services.AddSingleton<IImportQuery>(_work);
            services.AddScoped<IEventHandler<AcquisitionSearchDue>, Recorder>();
            services.AddScoped<IEventHandler<AcquisitionAttemptFailed>, Recorder>();
            services.AddScoped<IEventHandler<AcquisitionSucceeded>, Recorder>();
        }, keepDatabase);

    private async Task<(Guid IntentId, Guid AttemptId)> DownloadingGoalAsync(Guid? target = null)
    {
        var targetId = target ?? Uuid7.New();
        var intentId = (await CommandsAsync(c => c.CreateIntentAsync(targetId, Uuid7.New(), "All"))).Value;
        await CommandsAsync(c => c.SelectCandidateAsync(Uuid7.New(), targetId, "g1", "magnet:g1"));
        await using var scope = _provider.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>().GetAsync(intentId);
        return (intentId, Assert.Single(detail!.Attempts).Id.Value);
    }

    private async Task SuperviseAsync(int times)
    {
        for (var i = 0; i < times; i++)
        {
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<GoalSupervisor>().SuperviseAsync();
        }
    }

    private async Task<AcquisitionIntentSummary> GetAsync(Guid intentId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>().GetAsync(intentId))!.Intent;
    }

    private async Task CommandsAsync(Func<IAcquisitionCommands, Task> act)
    {
        await using var scope = _provider.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>());
    }

    private async Task<T> CommandsAsync<T>(Func<IAcquisitionCommands, Task<T>> act)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>());
    }

    private async Task DrainCommandsAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<CommandProcessor>();
        while (await processor.ProcessBatchAsync() > 0)
        {
        }
    }

    private async Task DrainOutboxAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<OutboxRelay>();
        while (await relay.ProcessBatchAsync() > 0)
        {
        }
    }

    /// <summary>What Downloads and Import would answer, set by hand.</summary>
    private sealed class WorkInProgress : IDownloadQuery, IImportQuery
    {
        public ConcurrentDictionary<Guid, AttemptDownload> Downloads { get; } = [];

        public ConcurrentDictionary<Guid, DownloadImport> Imports { get; } = [];

        public Task<IReadOnlyList<AttemptDownload>> FindByAttemptsAsync(
            IReadOnlyCollection<Guid> attemptIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AttemptDownload>>([.. Downloads.Values.Where(d => attemptIds.Contains(d.AttemptId))]);

        public Task<IReadOnlyList<DownloadImport>> FindByDownloadsAsync(
            IReadOnlyCollection<Guid> downloadTaskIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DownloadImport>>([.. Imports.Values.Where(i => downloadTaskIds.Contains(i.DownloadTaskId))]);

        public Task<IReadOnlyList<WaitingDownloadSummary>> ListWaitingAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DownloadTaskSummary>> ListActiveAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DownloadTaskDetail?> GetAsync(DownloadTaskId id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TunnelEgressStatus> GetTunnelStatusAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ImportJobSummary>> ListAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ImportJobDetail?> GetAsync(ImportJobId jobId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Sink
    {
        public ConcurrentBag<AcquisitionSearchDue> SearchDue { get; } = [];

        public ConcurrentBag<AcquisitionAttemptFailed> AttemptFailed { get; } = [];

        public ConcurrentBag<AcquisitionSucceeded> Succeeded { get; } = [];
    }

    private sealed class Recorder(Sink sink)
        : IEventHandler<AcquisitionSearchDue>, IEventHandler<AcquisitionAttemptFailed>, IEventHandler<AcquisitionSucceeded>
    {
        public Task HandleAsync(AcquisitionSearchDue domainEvent, CancellationToken cancellationToken = default) =>
            Record(sink.SearchDue, domainEvent);

        public Task HandleAsync(AcquisitionAttemptFailed domainEvent, CancellationToken cancellationToken = default) =>
            Record(sink.AttemptFailed, domainEvent);

        public Task HandleAsync(AcquisitionSucceeded domainEvent, CancellationToken cancellationToken = default) =>
            Record(sink.Succeeded, domainEvent);

        private static Task Record<T>(ConcurrentBag<T> bag, T domainEvent)
        {
            bag.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
