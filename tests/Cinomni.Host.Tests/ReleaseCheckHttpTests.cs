using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Cinomni.Host.SystemInfo;
using Cinomni.Host.Updates;
using Cinomni.Identity.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The check for new releases over the real installation, with the network replaced by a handler that
/// records what was asked and answers what the test scripted: that nothing is asked until an administrator
/// says so, who may see it, what the console is told in each situation, and what a restart keeps.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class ReleaseCheckHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_release_check_http";
    private const string StatusUri = "/api/operations/updates";
    private const string CheckUri = "/api/operations/updates/check";
    private const string SettingUri = "/api/operations/settings/updates.channel";

    private readonly ScriptedGitHub _github = new();
    private readonly SteppedClock _clock = new();
    private InstallationTestHost _host = null!;
    private Guid _adminId;
    private string _admin = null!;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        _host = await StartAsync();
        (_adminId, _admin) = await _host.SignInAsync("operator", UserRole.Administrator);
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Nothing_is_ever_asked_until_an_administrator_turns_it_on()
    {
        var status = await StatusAsync();
        Assert.Equal("Off", status.GetProperty("channel").GetString());
        Assert.Equal("Off", status.GetProperty("state").GetString());
        Assert.Equal("0.1.0-alpha.5", status.GetProperty("installed").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("nextCheckAt").ValueKind);

        // The scheduled job, through the real scheduler and queue, several days running.
        for (var day = 0; day < 3; day++)
        {
            await RunScheduledJobAsync();
            _clock.Advance(TimeSpan.FromDays(1));
        }

        // The button.
        using var refused = await _host.SendAsync(HttpMethod.Post, CheckUri, _admin);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("updates.off", await ErrorOfAsync(refused));

        Assert.Empty(_github.Requests);
        await using var scope = _host.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().ReleaseChecks.AnyAsync());
    }

    [Fact]
    public async Task A_member_is_refused_and_learns_nothing()
    {
        await ChooseAsync("alpha");
        await CheckAsync();
        var asked = _github.Requests.Count;

        foreach (var (method, uri, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, StatusUri, null),
            (HttpMethod.Post, CheckUri, null),
            (HttpMethod.Put, SettingUri, new { value = "off", expectedVersion = 1 }),
        })
        {
            using var anonymous = await _host.SendAsync(method, uri, null, body);
            using var member = await _host.SendAsync(method, uri, _member, body);

            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
            Assert.DoesNotContain("0.1.0", await member.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal(asked, _github.Requests.Count);
        Assert.Equal("Alpha", (await StatusAsync()).GetProperty("channel").GetString());
    }

    [Fact]
    public async Task Turning_it_on_is_in_the_activity_log_with_who_did_it()
    {
        await ChooseAsync("beta");

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var line = json.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("subjectId").GetString() == "updates.channel");

        Assert.Equal("setting.changed", line.GetProperty("action").GetString());
        Assert.Contains(_adminId.ToString(), line.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("beta", line.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("https://elsewhere.example.test")]
    [InlineData("Alpha")]
    public async Task Only_the_three_channels_and_off_can_be_stored(string value)
    {
        using var response = await _host.SendAsync(HttpMethod.Put, SettingUri, _admin, new { value, expectedVersion = 0 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Off", (await StatusAsync()).GetProperty("channel").GetString());
    }

    [Fact]
    public async Task A_newer_release_is_shown_with_its_date_and_a_link_of_our_own()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(
            ScriptedGitHub.Release("0.1.0-alpha.9"),
            ScriptedGitHub.Release("0.1.0-alpha.10"),
            ScriptedGitHub.Release("0.1.0-alpha.11", draft: true)));
        await ChooseAsync("alpha");

        var (status, raw) = await CheckAsync();

        Assert.Equal("UpdateAvailable", status.GetProperty("state").GetString());
        var newest = status.GetProperty("newest");
        Assert.Equal("0.1.0-alpha.10", newest.GetProperty("version").GetString());
        Assert.Equal(
            "https://github.com/Cinomni/cinomni/releases/tag/0.1.0-alpha.10", newest.GetProperty("notesUrl").GetString());
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), newest.GetProperty("publishedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("failure").ValueKind);

        // Nothing of the answer goes through: not its links, not its notes.
        Assert.DoesNotContain("example.test", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("script", raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.1.0-alpha.5", "UpToDate")]
    [InlineData("0.1.0-alpha.5+0123456789abcdef0123456789abcdef01234567", "UpToDate")]
    [InlineData("0.1.0-alpha.4", "UpdateAvailable")]
    [InlineData("0.0.7-local", "UpdateAvailable")]
    [InlineData("0.1.0-beta.1", "InstalledIsNewer")]
    [InlineData("0.1.0", "InstalledIsNewer")]
    [InlineData("built by hand", "InstalledIsUnknown")]
    public async Task The_installed_version_is_compared_and_need_not_be_in_the_list(string installed, string expected)
    {
        await RestartAsync(installed: installed);
        await ChooseAsync("alpha");

        var (status, _) = await CheckAsync();

        Assert.Equal(expected, status.GetProperty("state").GetString());
        Assert.Equal(installed, status.GetProperty("installed").GetString());
        Assert.Equal("0.1.0-alpha.5", status.GetProperty("newest").GetProperty("version").GetString());
    }

    [Fact]
    public async Task Changing_the_channel_changes_the_answer_without_asking_again()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(
            ScriptedGitHub.Release("0.3.0-alpha.1"),
            ScriptedGitHub.Release("0.2.0-rc.1"),
            ScriptedGitHub.Release("0.1.0")));
        await ChooseAsync("alpha");
        var (alpha, _) = await CheckAsync();
        Assert.Equal("0.3.0-alpha.1", NewestOf(alpha));

        await ChooseAsync("beta", version: 1);
        Assert.Equal("0.2.0-rc.1", NewestOf(await StatusAsync()));

        await ChooseAsync("stable", version: 2);
        Assert.Equal("0.1.0", NewestOf(await StatusAsync()));

        Assert.Single(_github.Requests);
    }

    [Fact]
    public async Task A_channel_with_nothing_in_it_says_so()
    {
        await ChooseAsync("stable");

        var (status, _) = await CheckAsync();

        Assert.Equal("NothingInChannel", status.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("newest").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("lastSuccessAt").ValueKind);
    }

    [Fact]
    public async Task The_job_checks_once_a_day_and_the_second_time_only_asks_whether_anything_changed()
    {
        _github.AnswerWith(() =>
        {
            var response = ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6"));
            response.Headers.ETag = new EntityTagHeaderValue("\"first\"");
            return response;
        });
        await ChooseAsync("alpha");

        await RunScheduledJobAsync();
        await RunScheduledJobAsync();
        Assert.Single(_github.Requests);

        _clock.Advance(TimeSpan.FromHours(23));
        await RunScheduledJobAsync();
        Assert.Single(_github.Requests);

        _github.AnswerWith(() => new HttpResponseMessage(HttpStatusCode.NotModified));
        _clock.Advance(TimeSpan.FromHours(2));
        await RunScheduledJobAsync();

        Assert.Equal(2, _github.Requests.Count);
        Assert.Equal("\"first\"", _github.Requests[1].Headers["If-None-Match"]);
        var status = await StatusAsync();
        Assert.Equal("0.1.0-alpha.6", NewestOf(status));
        Assert.Equal(_clock.GetUtcNow(), status.GetProperty("lastSuccessAt").GetDateTimeOffset(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Checking_again_at_once_is_refused_with_the_time_to_wait()
    {
        await ChooseAsync("alpha");
        await CheckAsync();

        using var refused = await _host.SendAsync(HttpMethod.Post, CheckUri, _admin);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("updates.too_soon", await ErrorOfAsync(refused));
        Assert.Equal(ReleaseCheck.MinimumGap, refused.Headers.RetryAfter?.Delta);
        Assert.Single(_github.Requests);

        _clock.Advance(ReleaseCheck.MinimumGap);
        await CheckAsync();
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task Two_checks_at_the_same_moment_make_one_request()
    {
        await ChooseAsync("alpha");

        var both = await Task.WhenAll(
            _host.SendAsync(HttpMethod.Post, CheckUri, _admin),
            _host.SendAsync(HttpMethod.Post, CheckUri, _admin));

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.TooManyRequests],
            both.Select(response => response.StatusCode).Order());
        Assert.Single(_github.Requests);
    }

    [Fact]
    public async Task A_rate_limit_is_kept_by_the_button_and_the_job_and_across_a_restart()
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(
            403,
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", _clock.GetUtcNow().AddHours(3).ToUnixTimeSeconds().ToString())));
        await ChooseAsync("alpha");

        var (status, raw) = await CheckAsync();
        Assert.Equal("NotChecked", status.GetProperty("state").GetString());
        Assert.Equal("rate_limited", status.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(403, status.GetProperty("failure").GetProperty("status").GetInt32());
        Assert.DoesNotContain("sentinel-from-github", raw, StringComparison.Ordinal);

        await RestartAsync();
        _clock.Advance(TimeSpan.FromMinutes(170));
        using (var refused = await _host.SendAsync(HttpMethod.Post, CheckUri, _admin))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }

        await RunScheduledJobAsync();
        Assert.Single(_github.Requests);

        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6")));
        _clock.Advance(TimeSpan.FromMinutes(11));
        await RunScheduledJobAsync();
        Assert.Equal(2, _github.Requests.Count);
        Assert.Equal("UpdateAvailable", (await StatusAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_rate_limit_cannot_silence_the_check_for_more_than_a_day()
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(429, ("Retry-After", "2000000000")));
        await ChooseAsync("alpha");
        await CheckAsync();

        _clock.Advance(ReleaseCheck.Cadence + TimeSpan.FromMinutes(1));
        await CheckAsync();

        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task Without_a_connection_the_last_known_answer_stays_and_the_tries_get_further_apart()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6")));
        await ChooseAsync("alpha");
        await CheckAsync();
        var learnedAt = _clock.GetUtcNow();
        _clock.Advance(ReleaseCheck.Cadence);

        _github.Answer = (_, _) => throw new HttpRequestException("No such host is known.");
        await RunScheduledJobAsync();

        var status = await StatusAsync();
        Assert.Equal("UpdateAvailable", status.GetProperty("state").GetString());
        Assert.Equal("0.1.0-alpha.6", NewestOf(status));
        Assert.Equal("unreachable", status.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(learnedAt, status.GetProperty("lastSuccessAt").GetDateTimeOffset(), TimeSpan.FromSeconds(1));

        // One hour, then two, then four: a request every quarter of an hour would be neither polite nor useful.
        foreach (var hours in new[] { 1, 2, 4 })
        {
            var before = _github.Requests.Count;
            _clock.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(1));
            await RunScheduledJobAsync();
            Assert.Equal(before, _github.Requests.Count);

            _clock.Advance(TimeSpan.FromMinutes(1));
            await RunScheduledJobAsync();
            Assert.Equal(before + 1, _github.Requests.Count);
        }

        // It never piles up as a failed background task that asks for a person.
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Empty(await db.Commands.AsNoTracking().Where(c => c.CommandType == ReleaseCheckRegistration.JobName && c.State != CommandState.Completed).ToListAsync());
    }

    [Fact]
    public async Task An_installation_with_no_connection_starts_and_serves_with_the_check_on()
    {
        await ChooseAsync("alpha");
        _github.Answer = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };

        await RestartAsync();

        Assert.Empty(_github.Requests);
        foreach (var uri in new[] { "/api/system/info", "/api/catalog/works", "/api/operations/settings", StatusUri })
        {
            using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task A_restart_keeps_the_channel_the_answer_and_the_failure()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6")));
        await ChooseAsync("alpha");
        await CheckAsync();
        _clock.Advance(ReleaseCheck.MinimumGap);
        _github.AnswerWith(() => ScriptedGitHub.Status(503));
        var (before, _) = await CheckAsync();

        await RestartAsync();
        var after = await StatusAsync();

        Assert.Equal(before.GetRawText(), after.GetRawText());
        Assert.Equal("Alpha", after.GetProperty("channel").GetString());
        Assert.Equal("0.1.0-alpha.6", NewestOf(after));
        Assert.Equal("http_status", after.GetProperty("failure").GetProperty("reason").GetString());
        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task A_check_cut_short_by_a_restart_says_it_did_not_finish_and_is_made_again_later()
    {
        await ChooseAsync("alpha");
        using var stopping = new CancellationTokenSource();
        _github.Answer = async (_, cancellationToken) =>
        {
            await stopping.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var check = scope.ServiceProvider.GetRequiredService<ReleaseCheck>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.RunAsync(scheduled: true, stopping.Token));
        }

        await RestartAsync();
        Assert.Equal("unfinished", (await StatusAsync()).GetProperty("failure").GetProperty("reason").GetString());

        // Not at once: a process that dies on this must not ask again on every start.
        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.5")));
        await RunScheduledJobAsync();
        Assert.Single(_github.Requests);

        _clock.Advance(ReleaseCheck.FirstRetry);
        await RunScheduledJobAsync();
        Assert.Equal("UpToDate", (await StatusAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task An_old_answer_is_not_taken_for_being_up_to_date()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.5")));
        await ChooseAsync("alpha");
        Assert.Equal("UpToDate", (await CheckAsync()).Status.GetProperty("state").GetString());

        // Off for months, or a backup from then was restored: nobody has been asked since.
        await ChooseAsync("off", version: 1);
        _clock.Advance(TimeSpan.FromDays(90));
        await ChooseAsync("alpha", version: 2);

        var status = await StatusAsync();
        Assert.Equal("AnswerIsOld", status.GetProperty("state").GetString());
        Assert.Equal("0.1.0-alpha.5", NewestOf(status));
        await RunScheduledJobAsync();
        Assert.Equal("UpToDate", (await StatusAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_newer_release_is_still_newer_when_the_answer_is_old()
    {
        _github.AnswerWith(() => ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6")));
        await ChooseAsync("alpha");
        await CheckAsync();

        _clock.Advance(TimeSpan.FromDays(90));

        Assert.Equal("UpdateAvailable", (await StatusAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_clock_that_was_far_ahead_does_not_block_the_check_for_ever()
    {
        await ChooseAsync("alpha");
        _clock.Advance(TimeSpan.FromDays(300));
        await CheckAsync();

        _clock.Advance(TimeSpan.FromDays(-300));
        await CheckAsync();

        Assert.Equal(2, _github.Requests.Count);
    }

    [Fact]
    public async Task What_is_stored_is_checked_again_before_it_is_shown()
    {
        await ChooseAsync("alpha");
        await CheckAsync();
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            await db.ReleaseChecks.ExecuteUpdateAsync(set => set.SetProperty(
                r => r.Releases, """[{"Version":"9.9.9/../../../elsewhere","PublishedAt":"2026-12-01T10:00:00+00:00"}]"""));
        }

        var status = await StatusAsync();

        Assert.Equal("NothingInChannel", status.GetProperty("state").GetString());
        Assert.DoesNotContain("elsewhere", status.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_list_that_cannot_be_read_is_asked_for_whole_again()
    {
        _github.AnswerWith(() =>
        {
            var response = ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.6"));
            response.Headers.ETag = new EntityTagHeaderValue("\"first\"");
            return response;
        });
        await ChooseAsync("alpha");
        await CheckAsync();
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            await db.ReleaseChecks.ExecuteUpdateAsync(set => set.SetProperty(r => r.Releases, """{"not":"a list"}"""));
        }

        _clock.Advance(ReleaseCheck.MinimumGap);
        var (status, _) = await CheckAsync();

        // Asking whether it changed would be answered "no" for ever, and leave nothing to show.
        Assert.DoesNotContain("If-None-Match", _github.Requests[1].Headers.Keys);
        Assert.Equal("0.1.0-alpha.6", NewestOf(status));
    }

    [Fact]
    public async Task A_configured_value_that_names_no_channel_asks_nobody()
    {
        await RestartAsync(configuration: new Dictionary<string, string?> { ["Updates:Channel"] = "3" });

        await RunScheduledJobAsync();

        Assert.Equal("Off", (await StatusAsync()).GetProperty("channel").GetString());
        Assert.Empty(_github.Requests);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 24)]
    [InlineData(500, 24)]
    public void The_wait_after_a_failure_doubles_up_to_a_day(int failures, int hours)
    {
        Assert.Equal(TimeSpan.FromHours(hours), ReleaseCheck.RetryDelay(failures));
    }

    private Task<InstallationTestHost> StartAsync(
        string installed = "0.1.0-alpha.5",
        IReadOnlyDictionary<string, string?>? configuration = null,
        string? root = null) =>
        InstallationTestHost.StartAsync(
            Database,
            services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(BuildInfo.From(installed, new Version(0, 1, 0), null));
                services.AddHttpClient(GitHubReleaseFeed.ClientName).ConfigurePrimaryHttpMessageHandler(() => _github);
            },
            configuration,
            root,
            keepDatabase: root is not null);

    private async Task RestartAsync(
        string installed = "0.1.0-alpha.5", IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var root = _host.Root;
        await _host.StopAsync();
        _host = await StartAsync(installed, configuration, root);
    }

    /// <summary>
    /// One round of the scheduler and the queue with only this job due. The scheduler keeps the machine's
    /// time, so the job is made due by hand; whether the check itself is due is the installation's clock.
    /// </summary>
    private async Task RunScheduledJobAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        await db.ScheduledJobs.ExecuteUpdateAsync(set => set.SetProperty(
            job => job.NextDue,
            job => job.Name == ReleaseCheckRegistration.JobName ? DateTimeOffset.UtcNow.AddSeconds(-1) : DateTimeOffset.UtcNow.AddDays(400)));

        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<Scheduler>().RunDueJobsAsync());
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync());
    }

    private async Task ChooseAsync(string channel, long version = 0)
    {
        using var response = await _host.SendAsync(
            HttpMethod.Put, SettingUri, _admin, new { value = channel, expectedVersion = version });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<(JsonElement Status, string Raw)> CheckAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Post, CheckUri, _admin);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, raw);
        using var json = JsonDocument.Parse(raw);
        return (json.RootElement.Clone(), raw);
    }

    private async Task<JsonElement> StatusAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, StatusUri, _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private static string? NewestOf(JsonElement status) => status.GetProperty("newest").GetProperty("version").GetString();

    private static async Task<string?> ErrorOfAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetString();
    }

    /// <summary>The machine's time, moved by the test. It starts at the real one so sessions stay valid.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
