using Cinomni.Catalog.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Security;
using Cinomni.Library.Contracts;
using Cinomni.Playback.Application;
using Cinomni.Playback.Contracts;
using Cinomni.Playback.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cinomni.Playback.Tests;

/// <summary>
/// Resume points written before progress recorded a work read as hidden for members; the start-up pass
/// brings them back, and leaves the ones whose file is gone alone.
/// </summary>
public sealed class ProgressBackfillTests : IAsyncLifetime
{
    private static readonly Viewer Member = new(Uuid7.New(), IsAdministrator: false);

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await PlaybackTestHost.CreateAsync("cinomni_test_playback_backfill", new FakeMediaEncoder());

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task An_older_resume_point_reads_as_absent_until_the_pass_stamps_its_work()
    {
        var assetId = await RegisterAssetAsync();
        var orphan = Uuid7.New();
        await using (var scope = _provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlaybackDbContext>();
            db.Progress.Add(PlaybackProgress.Create(Member.UserId, assetId, DateTimeOffset.UtcNow));
            db.Progress.Add(PlaybackProgress.Create(Member.UserId, orphan, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        Assert.Empty(await ReadAsync(assetId));

        await using (var scope = _provider.CreateAsyncScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<ProgressBackfill>().RunAsync());
        }

        Assert.Single(await ReadAsync(assetId));

        // A second pass has nothing left to do for the stamped row, and the missing file is skipped, not retried in a loop.
        await using var again = _provider.CreateAsyncScope();
        Assert.Equal(0, await again.ServiceProvider.GetRequiredService<ProgressBackfill>().RunAsync());
    }

    private async Task<IReadOnlyList<PlaybackProgressView>> ReadAsync(Guid assetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPlaybackQuery>().GetProgressForAssetsAsync(Member, [assetId]);
    }

    private async Task<Guid> RegisterAssetAsync()
    {
        Guid workId;
        await using (var scope = _provider.CreateAsyncScope())
        {
            workId = (await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Alien", 1979, [], null)).Value.Value;
        }

        var assetId = Uuid7.New();
        var request = new RegisterMediaAssetRequest(
            assetId, workId, [Uuid7.New()], Path.Combine(Path.GetTempPath(), $"cinomni-backfill-{assetId}.mkv"), 2_000_000_000, "matroska",
            [new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false)]);
        await using var scope2 = _provider.CreateAsyncScope();
        await scope2.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(request);
        return assetId;
    }
}
