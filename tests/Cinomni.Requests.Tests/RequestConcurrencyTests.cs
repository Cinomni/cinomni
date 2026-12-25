using Cinomni.Requests.Contracts;
using Cinomni.Requests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Requests.Tests;

/// <summary>
/// What has to hold when two things happen at once, against PostgreSQL: one account cannot slip past its
/// open-request limit by submitting different titles together, and a request is decided exactly once.
/// Each racer has its own scope (its own context and connection), as two HTTP requests have.
/// </summary>
public sealed class RequestConcurrencyTests : IAsyncLifetime
{
    private static readonly Guid Alice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Operator = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtherOperator = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly FakeMetadataRefresh _metadata = new();
    private readonly RequestEventSink _events = new();
    private ServiceProvider? _provider;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task Different_titles_submitted_together_cannot_pass_the_limit()
    {
        await StartAsync("cinomni_test_requests_race_quota", limit: 1);

        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => SubmitAsync($"Title {i}", $"{i}")));

        Assert.Single(results, r => r.IsSuccess);
        Assert.All(results.Where(r => r.IsFailure), r => Assert.Equal("requests.quota_exceeded", r.Error.Code));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task The_same_title_asked_for_twice_together_by_one_account_is_one_request_and_both_succeed()
    {
        await StartAsync("cinomni_test_requests_race_same", limit: 0);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SubmitWithOutcomeAsync("The Matrix", "603")));

        Assert.All(outcomes, o => Assert.True(o.IsSuccess));
        Assert.Single(outcomes.Select(o => o.Value.Id).Distinct());
        Assert.Single(outcomes, o => !o.Value.AlreadyRequested);
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Approving_and_rejecting_together_has_one_winner_and_one_announcement()
    {
        await StartAsync("cinomni_test_requests_race_decision", limit: 0);
        var id = (await SubmitAsync("The Matrix", "603")).Value;

        var decisions = await Task.WhenAll(
            Decide(c => c.ApproveAsync(id, Operator)),
            Decide(c => c.RejectAsync(id, OtherOperator, "No room")));

        var winner = await StatusAsync(id);
        Assert.True(winner is MediaRequestStatus.Approved or MediaRequestStatus.Rejected);

        // The one who lost is told what the request now is, rather than succeeding over it.
        Assert.Single(decisions, d => d.IsFailure);
        Assert.Equal("requests.already_decided", decisions.Single(d => d.IsFailure).Error.Code);

        var announced = await EventNamesAsync();
        Assert.Equal(1, announced.Count(n => n is "requests.media-request-approved" or "requests.media-request-rejected"));
    }

    [Fact]
    public async Task Approving_twice_together_announces_once()
    {
        await StartAsync("cinomni_test_requests_race_approve", limit: 0);
        var id = (await SubmitAsync("The Matrix", "603")).Value;

        var decisions = await Task.WhenAll(
            Decide(c => c.ApproveAsync(id, Operator)),
            Decide(c => c.ApproveAsync(id, OtherOperator)),
            Decide(c => c.ApproveAsync(id, Operator)));

        Assert.All(decisions, d => Assert.True(d.IsSuccess));
        Assert.Equal(MediaRequestStatus.Approved, await StatusAsync(id));
        var announced = await EventNamesAsync();
        Assert.Equal(1, announced.Count(n => n == "requests.media-request-approved"));
    }

    private async Task StartAsync(string database, int limit)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Requests:DefaultOpenRequestLimit"] = limit.ToString() })
            .Build();
        _provider = await RequestsTestHost.CreateAsync(database, _metadata, _events, configuration);
    }

    private async Task<Cinomni.Kernel.Results.Result<MediaRequestId>> SubmitAsync(string title, string externalId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMediaRequestCommands>().SubmitAsync(
            new SubmitMediaRequest(title, null, "Tmdb", externalId, Alice, "alice"));
    }

    private async Task<Cinomni.Kernel.Results.Result<SubmittedRequest>> SubmitWithOutcomeAsync(string title, string externalId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMediaRequestCommands>().SubmitWithOutcomeAsync(
            new SubmitMediaRequest(title, null, "Tmdb", externalId, Alice, "alice"));
    }

    private async Task<Cinomni.Kernel.Results.Result> Decide(
        Func<IMediaRequestCommands, Task<Cinomni.Kernel.Results.Result>> action)
    {
        await Task.Yield();
        await using var scope = _provider!.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<IMediaRequestCommands>());
    }

    private async Task<int> CountAsync()
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RequestsDbContext>().MediaRequests.CountAsync();
    }

    private async Task<MediaRequestStatus> StatusAsync(MediaRequestId id)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<RequestsDbContext>()
            .MediaRequests.AsNoTracking().SingleAsync(r => r.Id == id.Value)).Status;
    }

    private async Task<IReadOnlyList<string>> EventNamesAsync()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<Cinomni.Operations.Persistence.OperationsDbContext>();
        return await operations.Database
            .SqlQueryRaw<string>("SELECT event_type AS \"Value\" FROM operations.outbox")
            .ToListAsync();
    }
}
