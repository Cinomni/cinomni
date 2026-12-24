using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// What the installation claims about its newest backup, everywhere it says something about it: the backup
/// status, the setup checklist, what needs attention and the diagnostic report. Taking a backup, checking it
/// and restoring it are three different facts, and none of them may be told from another.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class BackupStandingHttpTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Today = DateTimeOffset.UtcNow;

    private InstallationTestHost _host = null!;
    private string _admin = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync("cinomni_test_backup_standing");
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Nothing_taken_yet_claims_nothing_and_raises_nothing()
    {
        var status = await ReadAsync("/api/operations/backup");

        Assert.Equal("none", status.GetProperty("newest").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastVerified").ValueKind);
        Assert.Equal(("todo", "backup.none_yet"), await SetupStepAsync());
        Assert.Empty(await AttentionAsync());
    }

    [Fact]
    public async Task A_backup_that_was_only_taken_is_not_called_checked()
    {
        var stamp = await PutSetAsync(Today.AddHours(-1));

        var status = await ReadAsync("/api/operations/backup");

        AssertNewest(status, "unchecked", stamp);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastVerified").ValueKind);
        Assert.Equal(("done", null), await SetupStepAsync());
        Assert.Equal(("unchecked", 0), await DiagnosticsAsync());
    }

    [Fact]
    public async Task Checking_an_older_set_does_not_make_the_newest_one_look_checked()
    {
        var older = await PutSetAsync(Today.AddDays(-2));
        var newer = await PutSetAsync(Today.AddHours(-1));

        Assert.Equal("verified", await CheckAsync(older));

        var status = await ReadAsync("/api/operations/backup");
        AssertNewest(status, "unchecked", newer);
        Assert.Equal(older, status.GetProperty("lastVerified").GetProperty("name").GetString());
        Assert.Equal(("unchecked", 1), await DiagnosticsAsync());

        Assert.Equal("verified", await CheckAsync(newer));
        AssertNewest(await ReadAsync("/api/operations/backup"), "verified", newer);
    }

    [Fact]
    public async Task A_check_that_fails_after_a_good_one_is_what_counts_and_it_needs_somebody()
    {
        var older = await PutSetAsync(Today.AddDays(-2));
        var newer = await PutSetAsync(Today.AddHours(-1));
        Assert.Equal("verified", await CheckAsync(older));
        Assert.Equal("verified", await CheckAsync(newer));

        await File.AppendAllTextAsync(DumpOf(newer), "damaged");
        Assert.Equal("failed", await CheckAsync(newer));

        Assert.Equal(("todo", "backup.check_failed"), await SetupStepAsync());
        var item = Assert.Single(await AttentionAsync());
        Assert.Equal("Error", item.GetProperty("severity").GetString());
        Assert.Equal("backup.corrupt", item.GetProperty("code").GetString());

        var status = await ReadAsync("/api/operations/backup");
        AssertNewest(status, "check_failed", newer);
        Assert.Equal("backup.corrupt", status.GetProperty("newest").GetProperty("reasonCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(status.GetProperty("newest").GetProperty("nextAction").GetString()));
        Assert.Equal(older, status.GetProperty("lastVerified").GetProperty("name").GetString());
        Assert.Equal(("check_failed", 1), await DiagnosticsAsync());

        // Put right the way the advice says: another backup is taken.
        var latest = await PutSetAsync(Today);
        AssertNewest(await ReadAsync("/api/operations/backup"), "unchecked", latest);
        Assert.Empty(await AttentionAsync());
    }

    [Fact]
    public async Task A_newest_set_whose_files_are_gone_is_missing_even_with_an_older_one_beside_it()
    {
        var older = await PutSetAsync(Today.AddDays(-2));
        var newer = await PutSetAsync(Today.AddHours(-1));
        Assert.Equal("verified", await CheckAsync(older));
        File.Delete(DumpOf(newer));

        Assert.Equal(("todo", "backup.set_missing"), await SetupStepAsync());
        Assert.Equal("backup.set_missing", Assert.Single(await AttentionAsync()).GetProperty("code").GetString());

        var status = await ReadAsync("/api/operations/backup");
        AssertNewest(status, "missing", newer);
        Assert.Equal(older, status.GetProperty("lastVerified").GetProperty("name").GetString());

        // The whole folder goes, as when its drive is not mounted.
        Directory.Delete(_host.BackupRoot, recursive: true);
        var emptied = await ReadAsync("/api/operations/backup");
        AssertNewest(emptied, "missing", newer);
        Assert.Equal(JsonValueKind.Null, emptied.GetProperty("lastVerified").ValueKind);
    }

    [Fact]
    public async Task An_attempt_whose_set_retention_removed_says_its_files_are_gone()
    {
        var rotated = await PutSetAsync(Today.AddDays(-9));
        var kept = await PutSetAsync(Today.AddHours(-1));
        File.Delete(DumpOf(rotated));

        var status = await ReadAsync("/api/operations/backup");

        AssertNewest(status, "unchecked", kept);
        var present = status.GetProperty("recentRuns").EnumerateArray()
            .ToDictionary(run => run.GetProperty("stamp").GetString()!, run => run.GetProperty("setPresent").GetBoolean());
        Assert.Equal(new Dictionary<string, bool> { [rotated] = false, [kept] = true }, present);
        Assert.Empty(await AttentionAsync());
    }

    [Fact]
    public async Task A_restore_is_never_claimed_because_it_is_done_with_the_application_stopped()
    {
        var stamp = await PutSetAsync(Today.AddHours(-1));
        Assert.Equal("verified", await CheckAsync(stamp));

        Assert.Equal("unknown", (await ReadAsync("/api/operations/backup")).GetProperty("restoration").GetString());
        var report = await ReadAsync("/api/operations/diagnostics");
        Assert.Equal("unknown", report.GetProperty("backup").GetProperty("restoration").GetString());
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_is_unknown_and_never_an_error_or_an_empty_folder()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var stamp = await PutSetAsync(Today.AddHours(-1));
        File.SetUnixFileMode(_host.BackupRoot, UnixFileMode.None);
        try
        {
            var status = await ReadAsync("/api/operations/backup");

            AssertNewest(status, "unknown", stamp);
            Assert.False(status.GetProperty("setsAvailable").GetBoolean());
            Assert.Equal(("unavailable", "backup.folder_unreadable"), await SetupStepAsync());
            Assert.Equal(("unknown", null), await DiagnosticsAsync());
            Assert.Empty(await AttentionAsync());
        }
        finally
        {
            File.SetUnixFileMode(_host.BackupRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_dump_that_cannot_be_read_fails_its_check_instead_of_the_request()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        var stamp = await PutSetAsync(Today.AddHours(-1));
        File.SetUnixFileMode(DumpOf(stamp), UnixFileMode.None);

        Assert.Equal("failed", await CheckAsync(stamp));

        var newest = (await ReadAsync("/api/operations/backup")).GetProperty("newest");
        Assert.Equal("backup.set_unreadable", newest.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task A_history_that_cannot_be_read_is_unknown_and_not_the_absence_of_a_check()
    {
        var stamp = await PutSetAsync(Today.AddHours(-1));
        Assert.Equal("verified", await CheckAsync(stamp));

        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database
            .ExecuteSqlRawAsync("ALTER TABLE operations.backup_verification RENAME TO backup_verification_away");

        var status = await ReadAsync("/api/operations/backup");

        AssertNewest(status, "unknown", stamp);
        Assert.False(status.GetProperty("historyAvailable").GetBoolean());
        Assert.Equal(
            "unknown", status.GetProperty("sets")[0].GetProperty("verification").GetProperty("state").GetString());
        Assert.Equal("unavailable", (await SetupStepAsync()).State);
    }

    [Fact]
    public async Task The_web_client_knows_exactly_the_fields_and_states_the_server_sends()
    {
        await PutSetAsync(Today.AddHours(-1));
        var status = await ReadAsync("/api/operations/backup");
        var types = await File.ReadAllTextAsync(ClientTypesFile());

        Assert.Equal(FieldsOf(types, "BackupStatus"), NamesOf(status));
        Assert.Equal(FieldsOf(types, "BackupNewest"), NamesOf(status.GetProperty("newest")));
        Assert.Equal(FieldsOf(types, "BackupRun"), NamesOf(status.GetProperty("recentRuns")[0]));
        Assert.Equal(FieldsOf(types, "BackupSet"), NamesOf(status.GetProperty("sets")[0]));

        var union = Regex.Match(types, @"export type BackupState = ([^\n]+)").Groups[1].Value;
        Assert.Equal(
            BackupStates.All.Order(StringComparer.Ordinal),
            Regex.Matches(union, "'([a-z_]+)'").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }

    /// <summary>The names of an interface's own fields, as the client declares them.</summary>
    private static IEnumerable<string> FieldsOf(string types, string name)
    {
        var body = Regex.Match(types, $@"export interface {name} \{{\r?\n(.*?)\n\}}", RegexOptions.Singleline).Groups[1].Value;
        return Regex.Matches(body, @"^  ([a-zA-Z]+)\??:", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Order(StringComparer.Ordinal);
    }

    private static IEnumerable<string> NamesOf(JsonElement element) =>
        element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal);

    private static string ClientTypesFile()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, "web", "src", "api", "types.ts");
            if (File.Exists(file))
            {
                return file;
            }
        }

        throw new InvalidOperationException("web/src/api/types.ts was not found above the test assembly.");
    }

    private static void AssertNewest(JsonElement status, string state, string name)
    {
        var newest = status.GetProperty("newest");
        Assert.Equal((state, name), (newest.GetProperty("state").GetString(), newest.GetProperty("name").GetString()));
    }

    /// <summary>A complete set, and the journal row of the run that made it, as a backup leaves them.</summary>
    private async Task<string> PutSetAsync(DateTimeOffset at)
    {
        var stamp = BackupStore.StampFor(at);
        Directory.CreateDirectory(_host.BackupRoot);
        await File.WriteAllTextAsync(DumpOf(stamp), $"dump {stamp}");
        var size = new FileInfo(DumpOf(stamp)).Length;
        var manifest = new BackupManifest
        {
            CreatedAt = at,
            DumpFileName = Path.GetFileName(DumpOf(stamp)),
            DumpSizeBytes = size,
            DumpSha256 = await BackupStore.ComputeSha256Async(DumpOf(stamp)),
            Schemas = [new BackupSchemaState("operations", ["20260101000000_Initial"])],
        };
        await File.WriteAllTextAsync(Path.Combine(_host.BackupRoot, $"cinomni-{stamp}.manifest.json"), manifest.ToJson());

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        db.BackupRuns.Add(new BackupRun
        {
            Id = Uuid7.New(at),
            TriggeredBy = BackupTrigger.Scheduled,
            Outcome = BackupRunOutcome.Succeeded,
            StartedAt = at,
            CompletedAt = at,
            Stamp = stamp,
            DumpSizeBytes = size,
            DumpSha256 = manifest.DumpSha256,
        });
        await db.SaveChangesAsync();
        return stamp;
    }

    private string DumpOf(string stamp) => Path.Combine(_host.BackupRoot, $"cinomni-{stamp}.dump");

    private async Task<string?> CheckAsync(string stamp)
    {
        using var response = await _host.SendAsync(HttpMethod.Post, $"/api/operations/backup/{stamp}/verify", _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("state").GetString();
    }

    private async Task<(string? State, string? Reason)> SetupStepAsync()
    {
        var step = (await ReadAsync("/api/operations/setup")).GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "backups");
        return (step.GetProperty("state").GetString(), step.GetProperty("reason").GetString());
    }

    private async Task<IReadOnlyList<JsonElement>> AttentionAsync() =>
        [.. (await ReadAsync("/api/operations/attention")).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("kind").GetString() == "backup_failing")];

    private async Task<(string? State, int? Verified)> DiagnosticsAsync()
    {
        var backup = (await ReadAsync("/api/operations/diagnostics")).GetProperty("backup");
        var verified = backup.GetProperty("verifiedSets");
        return (backup.GetProperty("newestState").GetString(), verified.ValueKind == JsonValueKind.Null ? null : verified.GetInt32());
    }

    private async Task<JsonElement> ReadAsync(string uri)
    {
        using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}
