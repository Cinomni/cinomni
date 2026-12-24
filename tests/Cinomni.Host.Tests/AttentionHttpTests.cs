using System.Net;
using System.Text.Json;
using Cinomni.Acquisition.Contracts;
using Cinomni.Host.Operations.Attention;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Security;
using Cinomni.Notifications.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// <c>GET /api/operations/attention</c> over the real installation: only an administrator reads it, a goal
/// that gave up and a command that failed are listed with what to do, and the watch raises one notification
/// for each however often it looks and clears it once the cause is put right.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class AttentionHttpTests : IAsyncLifetime
{
    private InstallationTestHost _host = null!;
    private Guid _administrator;
    private string _admin = null!;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync("cinomni_test_attention_http");
        (_administrator, _admin) = await _host.SignInAsync("operator", UserRole.Administrator);
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Only_an_administrator_may_read_it()
    {
        using var anonymous = await _host.SendAsync(HttpMethod.Get, "/api/operations/attention", null);
        using var member = await _host.SendAsync(HttpMethod.Get, "/api/operations/attention", _member);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
    }

    [Fact]
    public async Task A_quiet_installation_has_nothing_that_needs_anybody()
    {
        var read = await ReadAsync();

        Assert.Equal(0, read.GetProperty("count").GetInt32());
        Assert.Empty(read.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_goal_that_gave_up_says_why_and_that_nothing_happens_until_somebody_retries()
    {
        await ExhaustedGoalAsync();

        var item = Assert.Single(Items(await ReadAsync(), "goal_exhausted"));

        Assert.Equal("Error", item.GetProperty("severity").GetString());
        Assert.Contains("dead torrent", item.GetProperty("cause").GetString(), StringComparison.Ordinal);
        Assert.Contains("until somebody retries", item.GetProperty("next").GetString(), StringComparison.Ordinal);
        Assert.Equal("link", item.GetProperty("action").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_failed_command_is_listed_with_its_retry_and_leaves_the_list_once_retried()
    {
        var id = await FailedCommandAsync();

        var item = Assert.Single(Items(await ReadAsync(), "command_failed"));
        var action = item.GetProperty("action");
        Assert.Equal("post", action.GetProperty("kind").GetString());
        Assert.Equal($"/api/operations/commands/{id}/retry", action.GetProperty("target").GetString());

        using var retry = await _host.SendAsync(HttpMethod.Post, action.GetProperty("target").GetString()!, _admin);
        using var again = await _host.SendAsync(HttpMethod.Post, action.GetProperty("target").GetString()!, _admin);
        using var memberTry = await _host.SendAsync(HttpMethod.Post, action.GetProperty("target").GetString()!, _member);

        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, memberTry.StatusCode);
        Assert.Empty(Items(await ReadAsync(), "command_failed"));
        using var unknown = await _host.SendAsync(HttpMethod.Post, $"/api/operations/commands/{Guid.NewGuid()}/retry", _admin);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task The_watch_raises_one_notification_per_condition_and_clears_it_when_the_cause_is_gone()
    {
        await ExhaustedGoalAsync();
        var commandId = await FailedCommandAsync();

        await WatchAsync();
        await WatchAsync();
        await WatchAsync();

        var raised = await InboxAsync();
        Assert.Equal(2, raised.Count);
        Assert.All(raised, n => Assert.Equal("needs-attention", n.Type));

        // The command is retried: its notice goes, the goal's stays, and nothing is raised twice.
        using var retry = await _host.SendAsync(HttpMethod.Post, $"/api/operations/commands/{commandId}/retry", _admin);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        await WatchAsync();

        var remaining = Assert.Single(await InboxAsync());
        Assert.Contains("Gave up", remaining.Title, StringComparison.Ordinal);

        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Cinomni.Acquisition.Persistence.AcquisitionDbContext>().Database
            .ExecuteSqlRawAsync("UPDATE acquisition.acquisition_intents SET state = 'Available'");
        await WatchAsync();
        Assert.Empty(await InboxAsync());
    }

    [Fact]
    public async Task A_condition_that_clears_and_comes_back_under_the_same_key_is_raised_again()
    {
        await ExhaustedGoalAsync();
        await WatchAsync();
        Assert.Single(await InboxAsync());

        await SetGoalStateAsync("Available");
        await WatchAsync();
        Assert.Empty(await InboxAsync());

        // Nothing about the failure changed, so the key is the one it had before.
        await SetGoalStateAsync("Exhausted");
        await WatchAsync();
        Assert.Single(await InboxAsync());
    }

    private async Task SetGoalStateAsync(string state)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Cinomni.Acquisition.Persistence.AcquisitionDbContext>().Database
            .ExecuteSqlInterpolatedAsync($"UPDATE acquisition.acquisition_intents SET state = {state}");
    }

    // -- arranging -------------------------------------------------------------------------------

    private async Task ExhaustedGoalAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>()
            .CreateIntentAsync(Uuid7.New(), Uuid7.New(), "All");
        await scope.ServiceProvider.GetRequiredService<Cinomni.Acquisition.Persistence.AcquisitionDbContext>().Database
            .ExecuteSqlRawAsync(
                "UPDATE acquisition.acquisition_intents SET state = 'Exhausted', last_failure_reason = 'dead torrent', "
                + "last_failure_class = 'Release', last_failure_code = 'downloads.stalled', last_failure_at = now()");
    }

    private async Task<Guid> FailedCommandAsync()
    {
        var id = Uuid7.New();
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO operations.command
                (id, command_type, payload, idempotency_key, state, attempts, max_attempts, queued_at, last_attempt_at, error)
            VALUES ({id}, 'downloads.check-storage', {"{}"}::jsonb, {"failed:" + id}, 'Failed', 5, 5, now(), now(), 'boom')
            """);
        return id;
    }

    // -- driving ---------------------------------------------------------------------------------

    private async Task<JsonElement> ReadAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/attention", _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Items(JsonElement read, string kind) =>
        read.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == kind).ToList();

    private async Task WatchAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICommandQueue>()
            .EnqueueAsync(new WatchAttentionCommand(), $"watch:{Uuid7.New()}");
        var processor = scope.ServiceProvider.GetRequiredService<CommandProcessor>();
        while (await processor.ProcessBatchAsync() > 0)
        {
        }
    }

    private async Task<IReadOnlyList<Notification>> InboxAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<INotificationQuery>()
            .ListAsync(new Viewer(_administrator, IsAdministrator: true), unreadOnly: false, limit: 50);
    }
}
