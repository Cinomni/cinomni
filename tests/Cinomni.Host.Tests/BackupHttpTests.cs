using System.Net;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The backup surface over the real installation, with <c>pg_dump</c> replaced by a fake so what is
/// asserted is the surface: who may call it, what it says, that a failure comes with a reason and a next
/// action and then a recovery, that it never leaks a path, and that two requests make one backup.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class BackupHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_backup_http";
    private const string PathSentinel = "/srv/private-sentinel/secret-library";

    private readonly ScriptedDumpRunner _runner = new();
    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private Guid _adminId;
    private string _member = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync(
            Database,
            services => services.AddSingleton<IDatabaseDumpRunner>(_runner));
        (_adminId, _admin) = await _host.SignInAsync("operator", UserRole.Administrator);
        _member = (await _host.SignInAsync("household-member", UserRole.Member)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Only_an_administrator_may_read_start_or_verify()
    {
        var calls = new[]
        {
            (HttpMethod.Get, "/api/operations/backup"),
            (HttpMethod.Post, "/api/operations/backup"),
            (HttpMethod.Post, "/api/operations/backup/20260101T000000Z/verify"),
        };

        foreach (var (method, uri) in calls)
        {
            using var anonymous = await _host.SendAsync(method, uri, null);
            using var member = await _host.SendAsync(method, uri, _member);

            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, member.StatusCode);
        }

        Assert.Equal(0, _runner.DumpCount);
    }

    [Fact]
    public async Task A_new_installation_has_no_backup_and_says_when_the_first_is_due()
    {
        var status = await StatusAsync();

        Assert.True(status.GetProperty("enabled").GetBoolean());
        Assert.False(status.GetProperty("running").GetBoolean());
        Assert.Equal(7, status.GetProperty("keepCount").GetInt32());
        Assert.Equal(86_400, status.GetProperty("intervalSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastSuccess").ValueKind);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastFailure").ValueKind);
        Assert.Empty(status.GetProperty("sets").EnumerateArray());
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("nextDueAt").ValueKind);
    }

    [Fact]
    public async Task Backing_up_now_answers_202_and_the_result_shows_with_who_asked_and_no_path()
    {
        using var accepted = await _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        var (status, raw) = await StatusWithBodyAsync();

        var success = status.GetProperty("lastSuccess");
        Assert.True(success.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.True(success.GetProperty("ageSeconds").GetDouble() < 60);

        var set = Assert.Single(status.GetProperty("sets").EnumerateArray());
        Assert.Equal(success.GetProperty("stamp").GetString(), set.GetProperty("name").GetString());
        Assert.Equal("never", set.GetProperty("verification").GetProperty("state").GetString());

        var run = Assert.Single(status.GetProperty("recentRuns").EnumerateArray());
        Assert.Equal("Manual", run.GetProperty("trigger").GetString());
        Assert.Equal("Succeeded", run.GetProperty("outcome").GetString());

        // No path, whatever the platform calls the temporary directory.
        Assert.DoesNotContain(_host.BackupRoot, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("cinomni-install-", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(".dump", raw, StringComparison.Ordinal);

        // The actor is kept on the journal row, and the request is in the activity log.
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal(_adminId, (await db.BackupRuns.AsNoTracking().SingleAsync()).TriggeredByUserId);
        var audit = await db.AdminAudit.AsNoTracking().SingleAsync(row => row.Action == "backup.created");
        Assert.Equal(_adminId, audit.ActorId);
        Assert.Equal("Succeeded", audit.Outcome);
    }

    [Fact]
    public async Task A_failed_backup_gives_a_code_and_a_next_action_never_the_message_and_the_next_one_recovers()
    {
        _runner.FailWith = new Error("backup.dump_failed", $"'pg_dump' wrote to {PathSentinel} and exited with 1.");

        using var accepted = await _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        var (failed, rawFailed) = await StatusWithBodyAsync();
        var failure = failed.GetProperty("lastFailure");
        Assert.Equal("backup.dump_failed", failure.GetProperty("reasonCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failure.GetProperty("nextAction").GetString()));
        Assert.False(failure.GetProperty("recoveredSince").GetBoolean());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("lastSuccess").ValueKind);
        Assert.DoesNotContain(PathSentinel, rawFailed, StringComparison.Ordinal);

        // The cause is fixed; nothing else has to change for the next attempt to work.
        _runner.FailWith = null;
        Assert.Equal(HttpStatusCode.Accepted, (await _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin)).StatusCode);
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        var recovered = await StatusAsync();
        Assert.Equal(JsonValueKind.Object, recovered.GetProperty("lastSuccess").ValueKind);
        Assert.True(recovered.GetProperty("lastFailure").GetProperty("recoveredSince").GetBoolean());
        Assert.Equal(2, recovered.GetProperty("recentRuns").GetArrayLength());

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var audits = await db.AdminAudit.AsNoTracking().Where(row => row.Action == "backup.created").OrderBy(row => row.At).ToListAsync();
        Assert.Equal(["Failed", "Succeeded"], audits.Select(row => row.Outcome));
        Assert.Equal("backup.dump_failed", audits[0].Detail);
        Assert.DoesNotContain(PathSentinel, string.Join('|', audits.Select(row => row.Detail)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_requests_at_the_same_moment_make_one_backup_and_the_other_gets_409()
    {
        _runner.Hold();

        var both = await Task.WhenAll(
            _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin),
            _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin));

        var codes = both.Select(response => response.StatusCode).OrderBy(code => (int)code).ToList();
        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], codes);

        var conflict = both.Single(response => response.StatusCode == HttpStatusCode.Conflict);
        using var body = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
        Assert.Equal("backup.in_progress", body.RootElement.GetProperty("error").GetString());

        // While it runs the status says so, and a third request is refused as well.
        Assert.True((await StatusAsync()).GetProperty("running").GetBoolean());
        using var third = await _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin);
        Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);

        _runner.Release();
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        Assert.Equal(1, _runner.DumpCount);
        Assert.False((await StatusAsync()).GetProperty("running").GetBoolean());
        Assert.Single((await StatusAsync()).GetProperty("sets").EnumerateArray());
    }

    [Fact]
    public async Task Verifying_a_set_keeps_the_result_and_who_asked_across_a_restart()
    {
        var name = await TakeOneAsync();

        using var verified = await _host.SendAsync(HttpMethod.Post, $"/api/operations/backup/{name}/verify", _admin);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        using var result = JsonDocument.Parse(await verified.Content.ReadAsStringAsync());
        Assert.Equal("verified", result.RootElement.GetProperty("state").GetString());

        // A restart: the application goes away, a new one starts on the same database and directory.
        var root = _host.Root;
        await _host.StopAsync();
        await using var restarted = await InstallationTestHost.StartAsync(
            Database,
            services => services.AddSingleton<IDatabaseDumpRunner>(_runner),
            root: root,
            keepDatabase: true);
        var token = (await SignInAgainAsync(restarted)).Token;

        using var response = await restarted.SendAsync(HttpMethod.Get, "/api/operations/backup", token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var verification = json.RootElement.GetProperty("sets")[0].GetProperty("verification");

        Assert.Equal("verified", verification.GetProperty("state").GetString());
        Assert.Equal(_adminId, verification.GetProperty("by").GetGuid());
        Assert.NotEqual(JsonValueKind.Null, verification.GetProperty("at").ValueKind);

        // The restart took the test's own host with it; the fixture's disposal must not fail on that.
        _host = restarted;
    }

    [Fact]
    public async Task A_damaged_set_fails_its_check_with_a_code_and_advice_and_says_so_afterwards()
    {
        var name = await TakeOneAsync();
        var dump = Directory.GetFiles(_host.BackupRoot, "*.dump").Single();
        await File.AppendAllTextAsync(dump, "tampered");

        using var verified = await _host.SendAsync(HttpMethod.Post, $"/api/operations/backup/{name}/verify", _admin);
        var raw = await verified.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(raw);

        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        Assert.Equal("failed", result.RootElement.GetProperty("state").GetString());
        Assert.Equal("backup.corrupt", result.RootElement.GetProperty("reasonCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.RootElement.GetProperty("nextAction").GetString()));

        var set = (await StatusAsync()).GetProperty("sets")[0].GetProperty("verification");
        Assert.Equal("failed", set.GetProperty("state").GetString());
        Assert.Equal("backup.corrupt", set.GetProperty("reasonCode").GetString());
    }

    [Theory]
    [InlineData("20200101T000000Z")]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("cinomni-20200101T000000Z.dump")]
    public async Task A_name_that_is_not_a_backup_is_a_404_and_never_looks_at_a_path(string name)
    {
        using var response = await _host.SendAsync(HttpMethod.Post, $"/api/operations/backup/{name}/verify", _admin);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_volume_below_its_floor_refuses_the_backup_and_the_next_attempt_after_recovery_works()
    {
        var drill = Path.Combine(_host.Root, "drill.txt");
        await using var host = await InstallationTestHost.StartAsync(
            "cinomni_test_backup_http_drill",
            services => services.AddSingleton<IDatabaseDumpRunner>(_runner),
            new Dictionary<string, string?>
            {
                ["Storage:AllowSimulation"] = "true",
                ["Storage:SimulationFile"] = drill,
            });
        File.WriteAllText(drill, "Backups=1000\n");
        var admin = (await host.SignInAsync("operator", UserRole.Administrator)).Token;

        using (var accepted = await host.SendAsync(HttpMethod.Post, "/api/operations/backup", admin))
        {
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        await host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        using (var response = await host.SendAsync(HttpMethod.Get, "/api/operations/backup", admin))
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("backup.storage_low", json.RootElement.GetProperty("lastFailure").GetProperty("reasonCode").GetString());
        }

        // Space is back (the drill file is read again a second later).
        File.WriteAllText(drill, "Backups=" + (500L * 1024 * 1024 * 1024));
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        await host.SendAsync(HttpMethod.Post, "/api/operations/backup", admin);
        await host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        using var after = await host.SendAsync(HttpMethod.Get, "/api/operations/backup", admin);
        using var recovered = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Object, recovered.RootElement.GetProperty("lastSuccess").ValueKind);
        Assert.True(recovered.RootElement.GetProperty("lastFailure").GetProperty("recoveredSince").GetBoolean());
    }

    [Fact]
    public async Task A_folder_that_lost_its_backups_is_written_to_only_after_an_administrator_accepts_it()
    {
        await TakeOneAsync();
        Directory.Delete(_host.BackupRoot, recursive: true);

        await StartAsync();

        Assert.False(Directory.Exists(_host.BackupRoot));
        var (refused, raw) = await StatusWithBodyAsync();
        Assert.Equal("backup.folder_not_recognized", refused.GetProperty("lastFailure").GetProperty("reasonCode").GetString());
        Assert.False(refused.GetProperty("lastFailure").GetProperty("recoveredSince").GetBoolean());
        Assert.DoesNotContain(_host.BackupRoot, raw, StringComparison.Ordinal);

        await StartAsync("?acceptFolder=false");
        Assert.False(Directory.Exists(_host.BackupRoot));

        await StartAsync("?acceptFolder=true");
        Assert.True((await StatusAsync()).GetProperty("lastFailure").GetProperty("recoveredSince").GetBoolean());

        // Known from now on by the set that run made, so nobody is asked again. A name lasts one second.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        await StartAsync();
        Assert.Equal(2, (await StatusAsync()).GetProperty("sets").GetArrayLength());

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var accepted = await db.AdminAudit.AsNoTracking().SingleAsync(row => row.Action == "backup.folder_accepted");
        Assert.Equal(_adminId, accepted.ActorId);
    }

    private async Task StartAsync(string query = "")
    {
        using var accepted = await _host.SendAsync(HttpMethod.Post, $"/api/operations/backup{query}", _admin);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;
    }

    private async Task<(Guid UserId, string Token)> SignInAgainAsync(InstallationTestHost host)
    {
        // The account exists already; a new session is all a restarted client needs.
        await using var scope = host.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<Cinomni.Identity.Application.ISessionService>();
        var authenticated = await scope.ServiceProvider
            .GetRequiredService<Cinomni.Identity.Application.IUserProvisioning>()
            .ListAsync();
        var admin = authenticated.Single(user => user.IsAdministrator);
        return (admin.Id.Value, (await sessions.IssueAsync(admin.Id)).Token);
    }

    private async Task<string> TakeOneAsync()
    {
        using var accepted = await _host.SendAsync(HttpMethod.Post, "/api/operations/backup", _admin);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await _host.Services.GetRequiredService<ManualBackupRunner>().WhenIdle;

        return (await StatusAsync()).GetProperty("sets")[0].GetProperty("name").GetString()!;
    }

    private async Task<JsonElement> StatusAsync() => (await StatusWithBodyAsync()).Status;

    private async Task<(JsonElement Status, string Raw)> StatusWithBodyAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/backup", _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        return (JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    private sealed class ScriptedDumpRunner : IDatabaseDumpRunner
    {
        private TaskCompletionSource? _gate;

        public Error? FailWith { get; set; }

        public int DumpCount { get; private set; }

        public void Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate?.TrySetResult();

        public async Task<Result> DumpAsync(string targetFile, CancellationToken cancellationToken = default)
        {
            if (_gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            DumpCount++;
            await File.WriteAllTextAsync(targetFile, $"fake dump {DumpCount} {Guid.NewGuid():N}", cancellationToken);

            return FailWith is { } error ? Result.Failure(error) : Result.Success();
        }

        public Task<Result> RestoreAsync(string sourceFile, string databaseName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<string>> ProbeVersionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("pg_dump (PostgreSQL) 16.0 (fake)"));
    }
}
