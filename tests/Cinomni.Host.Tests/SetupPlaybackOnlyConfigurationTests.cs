using System.Text.Json;
using Cinomni.Identity.Contracts;

namespace Cinomni.Host.Tests;

/// <summary>
/// An installation started without a download engine has already said it only plays: the acquisition
/// steps are left out and the checklist does not wait for a decision to be recorded.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class SetupPlaybackOnlyConfigurationTests
{
    private const string Database = "cinomni_test_setup_playback_only_config";

    [Fact]
    public async Task No_download_engine_in_the_configuration_skips_the_acquisition_steps_without_a_decision()
    {
        await using var host = await InstallationTestHost.StartAsync(
            Database,
            configuration: new Dictionary<string, string?> { ["Downloads:Engine"] = "None" });
        var admin = (await host.SignInAsync("operator", UserRole.Administrator)).Token;

        using var response = await host.SendAsync(HttpMethod.Get, "/api/operations/setup", admin);
        var steps = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(steps.GetProperty("playbackOnly").GetBoolean());
        Assert.True(steps.GetProperty("playbackOnlyByConfiguration").GetBoolean());

        foreach (var id in new[] { "sources", "engine", "subtitles" })
        {
            Assert.Equal("skipped", StateOf(steps, id));
        }

        var engine = steps.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "engine");
        Assert.Equal("downloads.not_configured", engine.GetProperty("reason").GetString());

        // The core steps are still asked for.
        Assert.Equal("todo", StateOf(steps, "adoption"));
    }

    private static string? StateOf(JsonElement setup, string id) =>
        setup.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id).GetProperty("state").GetString();
}
