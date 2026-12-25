using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinomni.Identity.Contracts;
using Cinomni.Operations.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// What a person reads about a setting calls it by the name it has on the settings page. The key stays where it
/// identifies the setting: in the address, in <c>keys</c> and in <c>subjectId</c>.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class SettingNamesHttpTests : IAsyncLifetime
{
    private InstallationTestHost _host = null!;
    private string _admin = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync(
            "cinomni_test_setting_names",
            configuration: new Dictionary<string, string?> { ["Import:LibraryFolders:MaxFiles"] = "1000" });
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("backup.keepCount", "0", "Backups to keep")]
    [InlineData("monitoring.searchDelay", "later", "Search delay after air")]
    [InlineData("playback.videoQuality", "99", "Video quality (15–40)")]
    [InlineData("import.movieNaming", "Whatever", "Movie file names")]
    [InlineData("retention.operations.outboxRetention", "60.00:00:00", "Outbox retention")]
    public async Task A_refused_value_is_explained_with_the_name_of_the_setting(string key, string value, string name)
    {
        var body = await RefusalAsync(key, value, expectedVersion: 0, HttpStatusCode.BadRequest);

        var message = body.GetProperty("message").GetString()!;
        Assert.Contains(name, message, StringComparison.Ordinal);
        Assert.DoesNotMatch(RawKey, message);
        Assert.Contains(key, body.GetProperty("keys").EnumerateArray().Select(k => k.GetString()));
    }

    [Fact]
    public async Task A_setting_somebody_else_changed_is_named_too()
    {
        var body = await RefusalAsync("backup.keepCount", "5", expectedVersion: 7, HttpStatusCode.Conflict);

        Assert.Contains("Backups to keep", body.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotMatch(RawKey, body.GetProperty("message").GetString()!);
    }

    [Fact]
    public async Task The_activity_log_calls_a_setting_by_its_name()
    {
        using (var saved = await _host.SendAsync(
            HttpMethod.Put, "/api/operations/settings/backup.keepCount", _admin, new { value = "5", expectedVersion = 0 }))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/audit", _admin);
        var line = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
            .First(item => item.GetProperty("source").GetString() == "setting");
        Assert.Equal(
            ("backup.keepCount", "Backups to keep"),
            (line.GetProperty("subjectId").GetString(), line.GetProperty("subjectLabel").GetString()));
    }

    /// <summary>A setting the page has no name for is not shown there at all, so this covers that as well.</summary>
    [Fact]
    public void Every_setting_is_called_what_the_settings_page_calls_it()
    {
        var page = Regex.Matches(
                WebSource.Read("features/console/SettingsPage.tsx"),
                @"^  '([a-zA-Z.]+)': \{(?:[^}]*?)label: '([^']+)'",
                RegexOptions.Multiline)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);

        var settings = _host.Services.GetServices<SettingDefinition>().Select(definition => definition.Key).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(settings, page.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(settings.Select(key => page[key]), settings.Select(Operations.SettingNames.Of));
        // Outside its section of the page a name has to say by itself which setting it is.
        Assert.Equal(settings.Count, page.Values.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>A dotted key, a configuration path or an environment variable.</summary>
    private const string RawKey = @"\b[a-z]+(\.[a-z]+[A-Za-z]*)+\b|\b[A-Z]\w+(:[A-Z]\w+)+|\bCINOMNI_[A-Z_]+|\b[A-Z]\w+__[A-Z]\w+";

    private async Task<JsonElement> RefusalAsync(string key, string value, long expectedVersion, HttpStatusCode expected)
    {
        using var response = await _host.SendAsync(
            HttpMethod.Put, $"/api/operations/settings/{key}", _admin, new { value, expectedVersion });
        Assert.Equal(expected, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}
