using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// What an administrator does to a goal that is in the middle of a download, and what happens to the
/// transfer: called off, taken over by a release somebody chose, or made pointless because the content
/// arrived another way. The transfer goes, once, and nothing is held against the release unless it was bad.
/// </summary>
public sealed class GoalActionsScenarioTests : IAsyncLifetime
{
    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_goal_actions");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task Calling_off_an_attempt_removes_its_transfer_once_even_when_everything_is_delivered_again()
    {
        var film = await _installation.WantFilmAsync("Called Off");
        var release = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(release, "downloading");
        Assert.True(_installation.Fakes.Engine.Holds(release.DownloadUrl));

        var goalId = (await _installation.GoalAsync(film)).Intent.Id.Value;
        var result = await _installation.InScopeAsync(services =>
            services.GetRequiredService<IAcquisitionCommands>().CancelAttemptAsync(goalId));
        await _installation.Driver.DrainAsync();
        await _installation.RestartAsync();
        await _installation.DeliverEverythingAgainAsync();

        Assert.True(result.IsSuccess);
        Assert.False(_installation.Fakes.Engine.Holds(release.DownloadUrl));
        var goal = (await _installation.GoalAsync(film)).Intent;
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(0, goal.AttemptCount);
        Assert.Equal(FailureClass.Manual, goal.LastFailure!.Class);
        var failed = Assert.Single(_installation.AttemptsFailed.DistinctBy(e => e.AttemptId));
        Assert.Equal(AcquisitionFailureCodes.CancelledByPerson, failed.Code);
    }

    [Fact]
    public async Task A_release_chosen_over_a_busy_goal_replaces_the_transfer_and_the_film_arrives_once()
    {
        var film = await _installation.WantFilmAsync("Chosen Instead");
        var first = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(first, "downloading");
        var second = _installation.Offer(film);

        await _installation.InScopeAsync(async services =>
        {
            Assert.True((await services.GetRequiredService<IGoalChoice>().ClearTheWayAsync(film.TargetId)).IsSuccess);
            await services.GetRequiredService<IAcquisitionCommands>().SelectCandidateAsync(
                Uuid7.New(), film.TargetId, second.Guid, second.DownloadUrl, [film.WorkId], chosenByHand: true);
        });
        await _installation.Driver.DrainAsync();
        await _installation.FinishAsync(second);

        Assert.False(_installation.Fakes.Engine.Holds(first.DownloadUrl));
        var goal = await _installation.GoalAsync(film);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.Equal([first.Guid, second.Guid], goal.Attempts.OrderBy(a => a.Ordinal).Select(a => a.ReleaseGuid));
        Assert.Equal(AttemptState.Imported, goal.Attempts.Single(a => a.ReleaseGuid == second.Guid).State);
        Assert.Single(await _installation.AssetsOfAsync(film));
    }

    [Fact]
    public async Task A_goal_whose_content_arrived_another_way_lets_its_transfer_go()
    {
        var film = await _installation.WantFilmAsync("Arrived Elsewhere");
        var release = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(release, "downloading");

        await _installation.InScopeAsync(services => services.GetRequiredService<IAcquisitionCommands>()
            .MarkUnitsSatisfiedAsync([film.WorkId], Uuid7.New()));
        await _installation.Driver.DrainAsync();
        await _installation.RestartAsync();
        await _installation.DeliverEverythingAgainAsync();

        var goal = await _installation.GoalAsync(film);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.False(_installation.Fakes.Engine.Holds(release.DownloadUrl));
        var attempt = Assert.Single(goal.Attempts);
        Assert.Equal(AcquisitionFailureCodes.SatisfiedElsewhere, attempt.FailureCode);
        Assert.Empty(_installation.AttemptsFailed); // nobody blames the release for being late
    }
}
