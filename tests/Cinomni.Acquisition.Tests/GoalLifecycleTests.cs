using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Persistence;
using Cinomni.Kernel.Failures;

namespace Cinomni.Acquisition.Tests;

/// <summary>
/// What a failure costs a goal, by whose fault it was, and the promise behind all of it: whatever goes
/// wrong and whenever it does, the goal always has something it does next, or says plainly that it gave up.
/// Pure logic, no database.
/// </summary>
public sealed class GoalLifecycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static readonly Failure DiskFull = new("The disk is full.", FailureClass.Environment, "downloads.storage_low");

    [Fact]
    public void A_bad_release_spends_the_attempt_and_another_one_is_looked_for_at_once()
    {
        var intent = Downloading();

        intent.MarkDownloadFailed(new Failure("dead swarm", FailureClass.Release, "downloads.stalled"), T0);

        Assert.Equal(IntentState.Searching, intent.State);
        Assert.Equal(1, intent.AttemptCount);
        Assert.Equal(0, intent.OutsideFailures);
        Assert.Equal(T0 + GoalRetry.AfterBadRelease, intent.NextActionAt);
        Assert.False(intent.IsWaitingOut(T0)); // the next candidate is welcome the moment it is found
        Assert.Equal("dead swarm", intent.LastFailureReason);
        Assert.Equal("downloads.stalled", intent.LastFailureCode);
        Assert.Equal(FailureClass.Release, intent.LastFailureClass);
        Assert.Equal(T0, intent.LastFailureAt);

        var attempt = Assert.Single(intent.Attempts);
        Assert.Equal(FailureClass.Release, attempt.FailureClass);
        Assert.Equal("downloads.stalled", attempt.FailureCode);
    }

    [Theory]
    [InlineData(FailureClass.Environment)]
    [InlineData(FailureClass.Provider)]
    public void Trouble_outside_the_release_gives_the_attempt_back_and_waits_longer_each_time(FailureClass failureClass)
    {
        var intent = Searching();
        var now = T0;
        var waits = new List<TimeSpan>();
        for (var i = 0; i < 9; i++)
        {
            intent.SelectCandidate(Guid.NewGuid(), "same-release", "magnet:x", now);
            intent.MarkDownloadFailed(new Failure("not now", failureClass), now);

            Assert.Equal(IntentState.Searching, intent.State);
            Assert.Equal(0, intent.AttemptCount);
            Assert.True(intent.IsWaitingOut(now));
            waits.Add(intent.NextActionAt!.Value - now);
            now = intent.NextActionAt.Value;
            Assert.False(intent.IsWaitingOut(now));
        }

        Assert.Equal([5, 10, 20, 40, 80, 160, 320, 360, 360], waits.Select(w => (int)w.TotalMinutes));

        // Every try is on record under a number of its own, even though none of them counted.
        Assert.Equal(Enumerable.Range(1, 9), intent.Attempts.Select(a => a.Ordinal));
    }

    [Fact]
    public void The_same_outside_trouble_ends_the_goal_only_after_days()
    {
        var intent = Searching();
        var now = T0;
        while (intent.State == IntentState.Searching)
        {
            intent.SelectCandidate(Guid.NewGuid(), "g", "magnet:g", now);
            intent.MarkDownloadFailed(DiskFull, now);
            now = intent.NextActionAt ?? now;
        }

        Assert.Equal(IntentState.Exhausted, intent.State);
        Assert.Equal(GoalRetry.MaxOutsideFailures, intent.Attempts.Count);
        Assert.True(now - T0 > TimeSpan.FromDays(4), $"it gave up after {now - T0}");
        Assert.Equal("The disk is full.", intent.LastFailureReason);

        // And a person gets it going again with a clean slate.
        Assert.True(intent.RetryNow(now, extraAttempts: 5));
        Assert.Equal(0, intent.OutsideFailures);
        Assert.Equal(now, intent.NextActionAt);
        Assert.False(intent.IsWaitingOut(now));
    }

    [Fact]
    public void A_download_a_person_stopped_costs_nothing_and_is_not_started_again_at_once()
    {
        var intent = Downloading();

        intent.MarkDownloadFailed(new Failure("removed", FailureClass.Manual), T0);

        Assert.Equal(IntentState.Searching, intent.State);
        Assert.Equal(0, intent.AttemptCount);
        Assert.Equal(0, intent.OutsideFailures);
        Assert.True(intent.IsWaitingOut(T0));
        Assert.Equal(T0 + GoalRetry.AfterManualStop, intent.NextActionAt);
    }

    [Fact]
    public void A_bad_release_after_outside_trouble_starts_the_waits_over()
    {
        var intent = Downloading();
        intent.MarkDownloadFailed(DiskFull, T0);
        intent.SelectCandidate(Guid.NewGuid(), "g2", "magnet:g2", T0);
        intent.MarkDownloadFailed("bad", T0);

        Assert.Equal(0, intent.OutsideFailures);
        Assert.Equal(1, intent.AttemptCount);
    }

    [Fact]
    public void A_goal_loaded_with_its_attempts_out_of_order_still_closes_the_latest()
    {
        // EF loads an included collection in no particular order.
        var intent = Downloading();
        intent.MarkDownloadFailed("first", T0);
        intent.SelectCandidate(Guid.NewGuid(), "g2", "magnet:g2", T0);
        intent.Attempts.Reverse();

        intent.MarkDownloadFailed("second", T0);

        Assert.Equal("first", intent.Attempts.Single(a => a.Ordinal == 1).FailureReason);
        Assert.Equal("second", intent.Attempts.Single(a => a.Ordinal == 2).FailureReason);
        Assert.Equal(3, intent.NextOrdinal);
    }

    [Fact]
    public void Content_that_lands_after_the_goal_gave_up_still_meets_it()
    {
        var intent = Searching(maxAttempts: 1);
        intent.SelectCandidate(Guid.NewGuid(), "g", "magnet:g", T0);
        intent.MarkDownloadFailed("dead", T0);
        Assert.Equal(IntentState.Exhausted, intent.State);

        Assert.True(intent.MarkSatisfiedExternally(Guid.NewGuid(), T0));
        Assert.Equal(IntentState.Available, intent.State);
    }

    /// <summary>
    /// The property behind "a goal is never stuck", over every state the machine can reach in five steps:
    /// it always knows what it does next, a wait always has an end, and it only has nothing to do when it
    /// is met, cancelled, or has given up and says why.
    /// </summary>
    [Fact]
    public void From_every_state_every_failure_leads_to_a_state_with_a_next_action()
    {
        (string Name, Action<AcquisitionIntent> Apply)[] steps =
        [
            ("select", i => i.SelectCandidate(Guid.NewGuid(), "g", "magnet:g", T0)),
            ("downloaded", i => i.MarkDownloadCompleted(T0)),
            ("imported", i => i.MarkImported(T0)),
            ("satisfied", i => i.MarkSatisfiedExternally(Guid.NewGuid(), T0)),
            ("retry", i => i.RetryNow(T0, 2)),
            ("reopen", i => i.Reopen(T0)),
            .. Enum.GetValues<FailureClass>().SelectMany(c => new (string, Action<AcquisitionIntent>)[]
            {
                ($"called-off-{c}", i => i.AbandonAttempt(new Failure("why", c, AcquisitionFailureCodes.CancelledByPerson), T0)),
                ($"download-{c}", i => i.MarkDownloadFailed(new Failure("why", c), T0)),
                ($"import-{c}", i => i.MarkImportFailed(new Failure("why", c), T0)),
            }),
        ];

        var checkedStates = new HashSet<IntentState>();
        Explore([]);
        Assert.Equal(
            [IntentState.Searching, IntentState.Downloading, IntentState.Importing, IntentState.Available, IntentState.Exhausted],
            checkedStates.Order());

        void Explore(IReadOnlyList<int> path)
        {
            var intent = Searching(maxAttempts: 2);
            foreach (var step in path)
            {
                try
                {
                    steps[step].Apply(intent);
                }
                catch (InvalidOperationException)
                {
                    return; // not a step this state allows, and it changed nothing
                }
            }

            var trail = string.Join(" > ", path.Select(p => steps[p].Name));
            checkedStates.Add(intent.State);
            switch (intent.State)
            {
                case IntentState.Available:
                    Assert.Equal(GoalAction.None, intent.NextAction);
                    break;
                case IntentState.Exhausted:
                    Assert.Equal(GoalAction.None, intent.NextAction);
                    Assert.True(intent.LastFailureReason is { Length: > 0 }, trail);
                    Assert.NotNull(intent.LastFailureClass);
                    break;
                default:
                    Assert.True(intent.NextAction is not GoalAction.None, trail);
                    break;
            }

            // A wait only exists while searching, and it always has an end.
            Assert.True(intent.NextActionAt is null || intent.State == IntentState.Searching, trail);
            Assert.True(!intent.IsWaitingOut(T0) || intent.NextActionAt > T0, trail);
            Assert.True(intent.AttemptCount >= 0 && intent.AttemptCount <= intent.MaxAttempts, trail);
            Assert.Equal(intent.Attempts.Count, intent.Attempts.Select(a => a.Ordinal).Distinct().Count());

            if (path.Count < 5)
            {
                for (var next = 0; next < steps.Length; next++)
                {
                    Explore([.. path, next]);
                }
            }
        }
    }

    private static AcquisitionIntent Searching(int maxAttempts = 5)
    {
        var intent = AcquisitionIntent.Create(Guid.NewGuid(), Guid.NewGuid(), "All", T0, maxAttempts);
        intent.Plan(T0);
        return intent;
    }

    private static AcquisitionIntent Downloading()
    {
        var intent = Searching();
        intent.SelectCandidate(Guid.NewGuid(), "g1", "magnet:g1", T0);
        return intent;
    }
}
