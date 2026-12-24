using System.Net;
using System.Text.Json;
using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Messaging;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// An installation with <c>Downloads:Engine=None</c>: it is healthy with no sidecar to reach, acquisition
/// answers that it is not configured, and nothing that could only fail is started. The same checks on an
/// installation that says nothing show it behaves as it always did.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class PlaybackOnlyHttpTests : IAsyncLifetime
{
    private const string NoneDatabase = "cinomni_test_playback_only_http";
    private const string DefaultDatabase = "cinomni_test_playback_default_http";

    private InstallationTestHost _none = null!;
    private InstallationTestHost _default = null!;
    private string _noneAdmin = null!;
    private string _noneMember = null!;
    private string _defaultAdmin = null!;

    public async Task InitializeAsync()
    {
        _none = await InstallationTestHost.StartAsync(
            NoneDatabase,
            configuration: new Dictionary<string, string?> { ["Downloads:Engine"] = "None" });
        _noneAdmin = (await _none.SignInAsync("operator", UserRole.Administrator)).Token;
        _noneMember = (await _none.SignInAsync("household-member", UserRole.Member)).Token;

        _default = await InstallationTestHost.StartAsync(DefaultDatabase);
        _defaultAdmin = (await _default.SignInAsync("operator", UserRole.Administrator)).Token;
    }

    public async Task DisposeAsync()
    {
        await _none.DisposeAsync();
        await _default.DisposeAsync();
    }

    [Fact]
    public async Task Readiness_is_healthy_with_no_sidecar_check_to_degrade()
    {
        using var response = await _none.SendAsync(HttpMethod.Get, "/health/ready", null);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.All(
            body.GetProperty("checks").EnumerateArray(),
            check => Assert.Equal("Healthy", check.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task An_installation_that_says_nothing_still_expects_its_sidecar()
    {
        using var response = await _default.SendAsync(HttpMethod.Get, "/health/ready", null);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("Degraded", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_interface_is_told_acquisition_is_off_and_why()
    {
        using var response = await _none.SendAsync(HttpMethod.Get, "/api/system/info", _noneMember);
        var acquisition = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("acquisition");

        Assert.False(acquisition.GetProperty("available").GetBoolean());
        Assert.Equal("downloads.not_configured", acquisition.GetProperty("reason").GetString());

        using var normal = await _default.SendAsync(HttpMethod.Get, "/api/system/info", _defaultAdmin);
        var usual = JsonDocument.Parse(await normal.Content.ReadAsStringAsync()).RootElement.GetProperty("acquisition");
        Assert.True(usual.GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, usual.GetProperty("reason").ValueKind);
    }

    [Theory]
    [InlineData("POST", "/api/requests")]
    [InlineData("POST", "/api/requests/00000000-0000-0000-0000-000000000001/approve")]
    [InlineData("POST", "/api/monitoring/targets/00000000-0000-0000-0000-000000000001/search")]
    [InlineData("POST", "/api/decision/targets/00000000-0000-0000-0000-000000000001/search")]
    [InlineData("POST", "/api/decision/evaluations/00000000-0000-0000-0000-000000000001/grab")]
    [InlineData("POST", "/api/acquisition/intents/00000000-0000-0000-0000-000000000001/retry")]
    [InlineData("POST", "/api/downloads/00000000-0000-0000-0000-000000000001/pause")]
    [InlineData("POST", "/api/downloads/00000000-0000-0000-0000-000000000001/remove")]
    public async Task Acquiring_answers_not_configured_before_anything_runs(string method, string uri)
    {
        using var response = await _none.SendAsync(new HttpMethod(method), uri, _noneAdmin, new { });
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("downloads.not_configured", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Reading_and_the_rest_of_the_application_are_untouched()
    {
        foreach (var uri in new[] { "/api/downloads", "/api/library/assets", "/api/catalog/works", "/api/requests" })
        {
            using var response = await _none.SendAsync(HttpMethod.Get, uri, _noneAdmin);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task An_installation_that_says_nothing_still_reaches_the_acquisition_code()
    {
        using var response = await _default.SendAsync(
            HttpMethod.Post, "/api/downloads/00000000-0000-0000-0000-000000000001/pause", _defaultAdmin, new { });

        Assert.NotEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Monitoring_a_title_starts_no_goal_and_leaves_no_failure()
    {
        await using var scope = _none.Services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<CreateAcquisitionIntentCommand>>();

        var result = await handler.HandleAsync(
            new CreateAcquisitionIntentCommand(Guid.NewGuid(), Guid.NewGuid(), "Movie", null));

        Assert.True(result.IsSuccess);
        var intents = scope.ServiceProvider.GetRequiredService<IAcquisitionQuery>();
        Assert.Empty(await intents.ListAsync());
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal(0, await operations.Commands.CountAsync(c => c.State == CommandState.Failed));
    }
}
