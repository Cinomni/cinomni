using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Library.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Library.Tests;

/// <summary>
/// The quality a file is held in is what the next release has to beat. A film wider than 16:9 is stored
/// without its black bars, so a 1080p one is 1920 by about 800: judged by its height alone it was held as
/// 720p, and the very release it came from looked better than it at every search for an upgrade.
/// </summary>
public sealed class HeldQualityTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await LibraryTestHost.CreateAsync("cinomni_test_library_held_quality");

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Theory]
    [InlineData(1920, 1080, "1080p")]
    [InlineData(1920, 800, "1080p")]
    [InlineData(3840, 1600, "2160p")]
    [InlineData(1280, 536, "720p")]
    [InlineData(1440, 1080, "1080p")] // 4:3, stored without the bars at its sides
    public async Task A_picture_without_its_bars_is_held_in_the_class_it_was_made_in(int width, int height, string expected)
    {
        var workId = Uuid7.New();
        await RegisterAsync(workId, width, height);

        Assert.Equal(new ReleaseQuality("Bluray", expected, "None", 1), await HeldAsync(workId));
    }

    [Fact]
    public async Task A_file_recorded_by_its_height_alone_is_read_as_what_it_is()
    {
        // What an installation that has been running for a while has on record for the same film.
        var workId = Uuid7.New();
        var assetId = await RegisterAsync(workId, 1920, 800);
        await using (var scope = _provider.CreateAsyncScope())
        {
            var old = new MediaQuality("Bluray", "720p", "None", 1).ToJson();
            await scope.ServiceProvider.GetRequiredService<LibraryDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE library.media_versions SET quality_json = {old}::jsonb WHERE asset_id = {assetId}");
        }

        Assert.Equal("1080p", (await HeldAsync(workId))!.Resolution);
    }

    [Fact]
    public async Task A_file_that_could_not_be_measured_is_held_as_its_release_said()
    {
        var workId = Uuid7.New();
        await RegisterAsync(workId, width: null, height: null);

        Assert.Equal("R1080p", (await HeldAsync(workId))!.Resolution);
    }

    [Fact]
    public async Task What_an_asset_was_registered_with_is_known_after_another_has_replaced_it()
    {
        var workId = Uuid7.New();
        var first = await RegisterAsync(workId, 1920, 800);
        await RegisterAsync(workId, 1280, 536);

        await using var scope = _provider.CreateAsyncScope();
        var registered = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>()
            .GetRegisteredQualitiesAsync([first, Uuid7.New()]);

        var file = Assert.Single(registered);
        Assert.Equal((first, new ReleaseQuality("Bluray", "1080p", "None", 1)), (file.AssetId, file.Quality));
        Assert.Equal([workId], file.UnitIds);
        Assert.Equal("720p", (await HeldAsync(workId))!.Resolution);
    }

    private async Task<ReleaseQuality?> HeldAsync(Guid workId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetCurrentQualityAsync(workId);
    }

    private async Task<Guid> RegisterAsync(Guid workId, int? width, int? height)
    {
        var assetId = Uuid7.New();
        MediaStreamInput[] streams = width is null
            ? []
            : [
                new(0, MediaStreamType.Audio, "ac3", "eng", 6, null, null, null, null, true, false),
                new(1, MediaStreamType.Video, "h264", null, null, width, height, 8, null, true, false),
            ];
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId, workId, [], $"/data/library/{workId}/film.mkv", 1_000, "matroska", streams,
            [workId], new ReleaseQuality("Bluray", "R1080p", "None", 1)));
        return assetId;
    }
}
