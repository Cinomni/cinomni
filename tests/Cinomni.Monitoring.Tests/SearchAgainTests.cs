using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Monitoring.Contracts;
using Cinomni.Monitoring.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Monitoring.Tests;

/// <summary>
/// A goal that waited out a failure gets its target searched again without sitting through the six hours
/// between two ordinary searches.
/// </summary>
public sealed class SearchAgainTests : IAsyncLifetime
{
    private readonly MonitoringEventSink _sink = new();
    private ServiceProvider _provider = null!;
    private MonitoringDriver _driver = null!;

    public async Task InitializeAsync()
    {
        _provider = await MonitoringTestHost.CreateAsync(
            "cinomni_test_monitoring_search_again", MonitoringEventSink.Register(_sink));
        _driver = new MonitoringDriver(_provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task A_due_search_lifts_the_cooldown_and_brings_the_sweep_forward()
    {
        var workId = await _driver.AddMovieAsync("The Matrix", 1999);
        await _driver.ApplyPolicyAsync(workId, MonitoringMode.All);
        await _driver.DrainAsync();
        await _driver.RunEvaluateMissingAsync();
        await _driver.RunEvaluateMissingAsync();
        await _driver.DrainAsync();
        Assert.Single(_sink.Searches); // the second sweep respected the cooldown

        var target = Assert.Single(await _driver.TargetsAsync(workId));
        var due = new AcquisitionSearchDue(Uuid7.New(), target.Id, DateTimeOffset.UtcNow);
        await _driver.PublishAsync(due);
        await _driver.PublishAsync(due); // the outbox delivers at least once
        await _driver.DrainAsync();

        await using (var scope = _provider.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Commands;
            Assert.Equal(1, await commands.CountAsync(c => c.CommandType == MonitoringCommandNames.SearchTargetAgain));

            // One sweep, held to the next whole minute so every target due by then shares it.
            var sweep = await commands.SingleAsync(c => c.CommandType == MonitoringCommandNames.EvaluateMissing);
            Assert.True(sweep.RunAfter > DateTimeOffset.UtcNow.AddMinutes(-1));
        }

        await _driver.RunEvaluateMissingAsync();
        await _driver.DrainAsync();
        Assert.Equal(2, _sink.Searches.Count);
    }

    [Fact]
    public async Task A_due_search_for_a_target_that_is_gone_ends_quietly()
    {
        await _driver.PublishAsync(new AcquisitionSearchDue(Uuid7.New(), Uuid7.New(), DateTimeOffset.UtcNow));
        await _driver.DrainAsync();

        await using var scope = _provider.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Commands
            .AnyAsync(c => c.CommandType == MonitoringCommandNames.EvaluateMissing));
    }
}
