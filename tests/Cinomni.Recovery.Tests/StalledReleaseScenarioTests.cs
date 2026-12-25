using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Kernel.Failures;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// A release nobody is sharing. It is given up once, for a reason that names it, and its goal looks for
/// one other release: not none because the news was lost in a restart, and not two because it was told twice.
/// </summary>
public sealed class StalledReleaseScenarioTests : IAsyncLifetime
{
    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_stalled");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task A_stalled_release_is_replaced_once_even_when_the_process_stops_right_after_giving_it_up()
    {
        // Arrange — a transfer that moves, stops moving, and is given up a day later.
        var film = await _installation.WantFilmAsync("Nobody Shares This");
        var dead = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(dead, "downloading", progress: 0.3);
        _installation.Clock.Now += TimeSpan.FromHours(25);
        await _installation.ReportUnheardAsync(dead, "downloading", progress: 0.3);
        await _installation.ReportUnheardAsync(dead, "downloading", progress: 0.3);

        // Act — the process stops before anybody heard, and what the relay had in hand is told again.
        await _installation.RestartAsync();
        await _installation.DeliverEverythingAgainAsync();

        // Assert — given up once, with whose fault it was.
        var failed = Assert.Single(_installation.AttemptsFailed.DistinctBy(e => e.AttemptId));
        Assert.Equal(dead.Guid, failed.ReleaseGuid);
        Assert.Equal(nameof(FailureClass.Release), failed.FailureClass);
        Assert.Equal(DownloadFailureCodes.Stalled, failed.Code);
        Assert.False(_installation.Fakes.Engine.Holds(dead.DownloadUrl));
        var searching = (await _installation.GoalAsync(film)).Intent;
        Assert.Equal(IntentState.Searching, searching.State);
        Assert.Equal(DownloadFailureCodes.Stalled, searching.LastFailure!.Code);
        Assert.Equal(GoalAction.Search, searching.NextAction);

        // Act — the search it asks for, once, and the answer.
        await _installation.PassAsync(TimeSpan.FromMinutes(5), looks: 3);
        Assert.Single(_installation.SearchesDue, due => due.TargetId == film.TargetId);
        var alive = await _installation.OfferAndChooseAsync(film);
        await _installation.FinishAsync(alive);

        // Assert — one replacement, and one film.
        var goal = await _installation.GoalAsync(film);
        Assert.Equal(IntentState.Available, goal.Intent.State);
        Assert.Equal([dead.Guid, alive.Guid], goal.Attempts.OrderBy(a => a.Ordinal).Select(a => a.ReleaseGuid));
        Assert.Single(await _installation.AssetsOfAsync(film));
    }

    [Fact]
    public async Task A_magnet_that_never_says_what_it_contains_is_given_up_long_before_a_stalled_transfer()
    {
        var film = await _installation.WantFilmAsync("Silent Magnet");
        var silent = await _installation.OfferAndChooseAsync(film);
        await _installation.Driver.ApplyStatusAsync(Unresolved(silent));
        _installation.Clock.Now += TimeSpan.FromHours(3);
        await _installation.Driver.ApplyStatusAsync(Unresolved(silent));

        var goal = (await _installation.GoalAsync(film)).Intent;
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(DownloadFailureCodes.MetadataTimeout, goal.LastFailure!.Code);
    }

    [Fact]
    public async Task A_transfer_the_engine_lost_and_never_takes_back_is_given_up_without_blaming_the_release()
    {
        // The engine answers and does not have it: no figures will ever arrive to call it stalled.
        var film = await _installation.WantFilmAsync("Lost By The Engine");
        var lost = await _installation.OfferAndChooseAsync(film);
        await _installation.ReportAsync(lost, "downloading");
        _installation.Fakes.Engine.ForgetEverything();
        _installation.Fakes.Engine.RefuseAdds = true;

        await _installation.PassAsync(TimeSpan.FromHours(1), looks: 23);
        Assert.Equal(IntentState.Downloading, (await _installation.GoalAsync(film)).Intent.State);
        await _installation.PassAsync(TimeSpan.FromHours(1), looks: 2);

        var goal = (await _installation.GoalAsync(film)).Intent;
        Assert.Equal(IntentState.Searching, goal.State);
        Assert.Equal(DownloadFailureCodes.Lost, goal.LastFailure!.Code);
        Assert.Equal(FailureClass.Environment, goal.LastFailure.Class);
        Assert.Equal(0, goal.AttemptCount);
    }

    private TorrentSnapshot Unresolved(OfferedRelease release) =>
        _installation.Fakes.Engine.SnapshotFor(release.DownloadUrl, "downloading_metadata") with { Name = string.Empty, Progress = 0 };
}
