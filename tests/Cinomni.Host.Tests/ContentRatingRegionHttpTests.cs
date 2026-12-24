using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cinomni.Catalog.Contracts;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Operations.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The classification region over the whole installation: one no list of age ratings exists for is refused,
/// because every limit set on an account would silently stop applying. One that is stored already keeps the
/// installation as it was and is brought to the administrator's attention.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class ContentRatingRegionHttpTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_rating_region";
    private const string Key = "metadata.contentRatingRegion";

    private InstallationTestHost _host = null!;
    private string _admin = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync(Database);
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("ZZ")]
    [InlineData("zz")]
    [InlineData("SE")]
    public async Task A_region_without_a_list_of_age_ratings_is_refused_and_the_one_in_use_stays(string region)
    {
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync("ES", 0)).Status);

        var (status, body) = await ChooseAsync(region, 1);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("settings.not_a_member", body.GetProperty("error").GetString());
        var message = body.GetProperty("message").GetString()!;
        Assert.All(ContentRatingScale.Regions, supported => Assert.Contains(supported, message, StringComparison.Ordinal));
        Assert.Equal("ES", (await ReadAsync("/api/catalog/content-ratings")).GetProperty("region").GetString());
    }

    [Theory]
    [InlineData("US")]
    [InlineData("DE")]
    [InlineData("gb")]
    [InlineData("")]
    public async Task A_region_with_a_list_or_none_at_all_is_accepted(string region)
    {
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync(region, 0)).Status);
        Assert.Empty(await AttentionAsync());
    }

    [Fact]
    public async Task A_stored_region_nobody_knows_changes_nothing_and_is_told_to_the_administrator()
    {
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync("ES", 0)).Status);
        var member = await LimitedMemberAsync();

        // What an earlier version accepted, still there after the upgrade.
        await StoreAsync("ZZ");
        await RestartAsync();

        var settings = await ReadAsync("/api/operations/settings");
        Assert.Equal("ZZ", settings.EnumerateArray().Single(s => s.GetProperty("key").GetString() == Key).GetProperty("value").GetString());

        // The limit is kept as it was set, and shown as not in force, exactly as before.
        var account = await PermissionsAsync(member);
        Assert.Equal("12", account.GetProperty("contentCeiling").GetString());
        Assert.False(account.GetProperty("contentCeilingApplies").GetBoolean());

        var item = Assert.Single(await AttentionAsync());
        Assert.Contains("ZZ", item.GetProperty("cause").GetString(), StringComparison.Ordinal);
        Assert.Equal("/console/settings", item.GetProperty("action").GetProperty("target").GetString());

        // Every other setting can still be changed.
        using var other = await _host.SendAsync(
            HttpMethod.Put, "/api/operations/settings/backup.keepCount", _admin, new { value = "5", expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        // Put right: the limit applies again, and nobody has to set it again.
        Assert.Equal(HttpStatusCode.OK, (await ChooseAsync("ES", 1)).Status);
        Assert.True((await PermissionsAsync(member)).GetProperty("contentCeilingApplies").GetBoolean());
        Assert.Empty(await AttentionAsync());
    }

    [Fact]
    public async Task A_region_fixed_by_configuration_is_told_as_well_and_never_stops_the_start()
    {
        await _host.StopAsync();
        _host = await InstallationTestHost.StartAsync(
            Database, configuration: new Dictionary<string, string?> { ["Metadata:ContentRatingRegion"] = "ZZ" });
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;

        Assert.Single(await AttentionAsync());
        Assert.Empty((await ReadAsync("/api/catalog/content-ratings")).GetProperty("certificates").EnumerateArray());
    }

    [Fact]
    public void The_settings_page_names_the_regions_the_server_accepts()
    {
        var hint = Regex.Match(
            WebSource.Read("features/console/SettingsPage.tsx"), $"'{Regex.Escape(Key)}': \\{{.*?hint: '([^']+)'", RegexOptions.Singleline);

        Assert.Equal(
            ContentRatingScale.Regions,
            Regex.Matches(hint.Groups[1].Value, @"\b[A-Z]{2}\b").Select(m => m.Value).Order(StringComparer.Ordinal));
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> ChooseAsync(string region, long version)
    {
        using var response = await _host.SendAsync(
            HttpMethod.Put, $"/api/operations/settings/{Key}", _admin, new { value = region, expectedVersion = version });
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw.Length == 0 ? default : JsonDocument.Parse(raw).RootElement.Clone());
    }

    private async Task<Guid> LimitedMemberAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>().CreateUserAsync(
            "household-member", InstallationTestHost.Password, UserRole.Member, new UserPermissions(true, false, null, "12"));
        Assert.True(created.IsSuccess);
        return created.Value.Value;
    }

    private async Task StoreAsync(string region)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var row = await db.Settings.FindAsync(Key);
        row!.Value = region;
        await db.SaveChangesAsync();
    }

    private async Task RestartAsync()
    {
        var root = _host.Root;
        await _host.StopAsync();
        _host = await InstallationTestHost.StartAsync(Database, root: root, keepDatabase: true);
        await using var scope = _host.Services.CreateAsyncScope();
        var operatorId = (await scope.ServiceProvider.GetRequiredService<IUserProvisioning>().ListAsync())
            .Single(user => user.IsAdministrator).Id;
        _admin = (await scope.ServiceProvider.GetRequiredService<ISessionService>().IssueAsync(operatorId)).Token;
    }

    private async Task<JsonElement> PermissionsAsync(Guid id) =>
        (await ReadAsync("/api/identity/users")).EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == id)
            .GetProperty("permissions");

    private async Task<IReadOnlyList<JsonElement>> AttentionAsync() =>
        [.. (await ReadAsync("/api/operations/attention")).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("kind").GetString() == "setting_without_effect")];

    private async Task<JsonElement> ReadAsync(string uri)
    {
        using var response = await _host.SendAsync(HttpMethod.Get, uri, _admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}
