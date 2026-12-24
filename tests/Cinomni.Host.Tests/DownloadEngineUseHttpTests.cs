using System.Net;
using System.Text.Json;
using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Host.Health;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cinomni.Host.Tests;

/// <summary>
/// An engine that does not answer, on an installation that has one configured. It is a fault as long as anything
/// is meant to be downloaded. It is not one once an administrator has chosen to only play and nothing is under
/// way, and the difference is read from what is recorded, never guessed.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class DownloadEngineUseHttpTests : IAsyncLifetime
{
    private readonly ScriptedProbe _probe = new();
    private InstallationTestHost _host = null!;
    private string _admin = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync("cinomni_test_engine_use", services =>
        {
            services.RemoveAll<IDownloadEngineProbe>();
            services.AddSingleton<IDownloadEngineProbe>(_probe);

            // Every read asks again, so a test does not wait for the shared answer to age.
            services.Replace(ServiceDescriptor.Singleton(sp => new ReadinessSnapshot(
                sp.GetRequiredService<HealthCheckService>(), TimeSpan.FromSeconds(-1))));
        });
        _admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task An_engine_that_does_not_answer_is_a_fault_until_somebody_chooses_to_only_play()
    {
        Assert.Equal(("Degraded", "Degraded"), await ReadinessAsync());

        await ChoosePlaybackOnlyAsync(true);
        Assert.Equal(("Healthy", "Healthy"), await ReadinessAsync());
        Assert.Equal(("skipped", "downloads.not_used"), await EngineStepAsync());

        // The choice is taken back: the engine is wanted again, and it still does not answer.
        await ChoosePlaybackOnlyAsync(false);
        Assert.Equal(("Degraded", "Degraded"), await ReadinessAsync());
        Assert.NotEqual("downloads.not_used", (await EngineStepAsync()).Reason);
    }

    [Theory]
    [InlineData("Searching", true)]
    [InlineData("Downloading", true)]
    [InlineData("Available", false)]
    [InlineData("Exhausted", false)]
    [InlineData("Cancelled", false)]
    public async Task A_title_still_being_acquired_needs_the_engine_whatever_was_chosen(string goal, bool needed)
    {
        await ChoosePlaybackOnlyAsync(true);
        await GoalAsync(goal);

        Assert.Equal(needed ? "Degraded" : "Healthy", (await ReadinessAsync()).Sidecar);
        Assert.Equal(!needed, (await EngineStepAsync()).Reason == "downloads.not_used");
    }

    [Fact]
    public async Task A_transfer_the_engine_still_holds_needs_it_whatever_was_chosen()
    {
        await ChoosePlaybackOnlyAsync(true);
        await TransferAsync();

        Assert.Equal(("Degraded", "Degraded"), await ReadinessAsync());

        _probe.Reachable = true;
        Assert.Equal(("Healthy", "Healthy"), await ReadinessAsync());
    }

    [Fact]
    public async Task A_choice_that_cannot_be_read_hides_nothing()
    {
        await ChoosePlaybackOnlyAsync(true);
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database
            .ExecuteSqlRawAsync("ALTER TABLE operations.setup_decision RENAME TO setup_decision_away");

        Assert.Equal(("Degraded", "Degraded"), await ReadinessAsync());
    }

    private async Task ChoosePlaybackOnlyAsync(bool skipped)
    {
        using var response = await _host.SendAsync(
            HttpMethod.Put, "/api/operations/setup/playback_only", _admin, new { skipped });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task GoalAsync(string state)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAcquisitionCommands>().CreateIntentAsync(Uuid7.New(), Uuid7.New(), "All");
        await scope.ServiceProvider.GetRequiredService<Cinomni.Acquisition.Persistence.AcquisitionDbContext>().Database
            .ExecuteSqlInterpolatedAsync($"UPDATE acquisition.acquisition_intents SET state = {state}");
    }

    private async Task TransferAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Cinomni.Downloads.Persistence.DownloadsDbContext>();
        db.Tasks.Add(Cinomni.Downloads.Persistence.DownloadTask.Create(
            intentId: Uuid7.New(),
            attemptId: Uuid7.New(),
            workId: Uuid7.New(),
            targetId: Uuid7.New(),
            releaseGuid: "generated-release",
            downloadUrl: "magnet:?xt=urn:btih:0000000000000000000000000000000000000000",
            savePath: Path.Combine(_host.Root, "downloads"),
            policy: Cinomni.Downloads.Persistence.SeedingPolicy.Unbounded,
            now: DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task<(string? Status, string? Sidecar)> ReadinessAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/health/ready", null);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var sidecar = json.RootElement.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("name").GetString() == "sidecar");

        // The anonymous answer stays a name and a status: why is not for everybody who can reach the port.
        Assert.Equal(["name", "status"], sidecar.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return (json.RootElement.GetProperty("status").GetString(), sidecar.GetProperty("status").GetString());
    }

    private async Task<(string? State, string? Reason)> EngineStepAsync()
    {
        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/setup", _admin);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var step = json.RootElement.GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetString() == "engine");
        return (step.GetProperty("state").GetString(), step.GetProperty("reason").GetString());
    }

    private sealed class ScriptedProbe : IDownloadEngineProbe
    {
        public bool Reachable { get; set; }

        public Task<bool> IsReachableAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(Reachable);
    }
}
