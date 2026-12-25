using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Library.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Library.Tests;

/// <summary>
/// What an import landed is told at least once and in no particular order. Of two versions of one title the one
/// that landed later plays, whichever of them the library hears of first.
/// </summary>
public sealed class LandingOrderTests : IAsyncLifetime
{
    private const string OldPath = "/data/library/Film.720p/Film.720p.mkv";
    private const string NewPath = "/data/library/Film.1080p/Film.1080p.mkv";

    private static readonly DateTimeOffset Before = new(2026, 12, 20, 21, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset After = Before.AddSeconds(4);

    private readonly Guid _work = Uuid7.New();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await LibraryTestHost.CreateAsync("cinomni_test_library_landing_order");

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Theory]
    [InlineData(NewPath)]
    [InlineData(OldPath)]
    public async Task One_that_landed_earlier_and_arrives_later_is_on_record_as_replaced(string newPath)
    {
        var later = await RegisterAsync(newPath, After);

        var earlier = await RegisterAsync(OldPath, Before);

        Assert.Equal((MediaAssetState.Active, MediaAssetState.Upgraded), (await StateOfAsync(later), await StateOfAsync(earlier)));
        Assert.Equal([new MediaAssetOvertaken(earlier, _work, later)], await PublishedAsync<MediaAssetOvertaken>(LibraryEventNames.MediaAssetOvertaken), SameAssets);
        Assert.Equal(later, Assert.Single(await PublishedAsync<MediaAssetRegistered>(LibraryEventNames.MediaAssetRegistered)).AssetId);
        Assert.Empty(await PublishedAsync<MediaAssetAvailabilityChanged>(LibraryEventNames.MediaAssetAvailabilityChanged));

        // The same news again.
        await RegisterAsync(OldPath, Before, earlier);
        await RegisterAsync(newPath, After, later);
        Assert.Equal((MediaAssetState.Active, MediaAssetState.Upgraded), (await StateOfAsync(later), await StateOfAsync(earlier)));
        Assert.Single(await PublishedAsync<MediaAssetOvertaken>(LibraryEventNames.MediaAssetOvertaken));
    }

    /// <summary>What was stored before the time travelled with it is taken in the order it arrives, as it always was.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Without_both_times_and_in_the_right_order_the_last_to_arrive_plays(bool isFirstKnown, bool isLastKnown)
    {
        var first = await RegisterAsync(OldPath, isFirstKnown ? Before : null);

        var last = await RegisterAsync(NewPath, isLastKnown ? After : null);

        Assert.Equal((MediaAssetState.Upgraded, MediaAssetState.Active), (await StateOfAsync(first), await StateOfAsync(last)));
        Assert.Empty(await PublishedAsync<MediaAssetOvertaken>(LibraryEventNames.MediaAssetOvertaken));
    }

    [Theory]
    [InlineData(NewPath, MediaAssetState.Upgraded, MediaAssetState.Active)]
    [InlineData(OldPath, MediaAssetState.Missing, MediaAssetState.Upgraded)]
    public async Task One_that_lost_its_file_gives_way_unless_it_had_landed_in_the_same_place(
        string newPath, MediaAssetState expectedOfLater, MediaAssetState expectedOfEarlier)
    {
        var later = await RegisterAsync(newPath, After);
        await InScopeAsync(commands => commands.MarkFileMissingAsync(later, revision: 1));

        var earlier = await RegisterAsync(OldPath, Before);

        Assert.Equal((expectedOfLater, expectedOfEarlier), (await StateOfAsync(later), await StateOfAsync(earlier)));
    }

    [Fact]
    public void A_registration_queued_before_it_carried_the_time_still_reads()
    {
        var command = (RegisterMediaAssetCommand)_provider.GetRequiredService<IMessageSerializer>().Deserialize(
            $$"""{ "assetId": "{{_work}}", "workId": "{{_work}}", "targetIds": [], "fullPath": "{{OldPath}}", "size": 7, "container": "matroska", "streams": [] }""",
            typeof(RegisterMediaAssetCommand));

        Assert.Equal((OldPath, 7L, (DateTimeOffset?)null), (command.FullPath, command.Size, command.LandedAt));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private static bool SameAssets(MediaAssetOvertaken expected, MediaAssetOvertaken actual) =>
        (expected.AssetId, expected.WorkId, expected.OvertakenBy) == (actual.AssetId, actual.WorkId, actual.OvertakenBy);

    private async Task<Guid> RegisterAsync(string path, DateTimeOffset? landedAt, Guid? assetId = null)
    {
        var id = assetId ?? Uuid7.New();
        await InScopeAsync(commands => commands.RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            id, _work, TargetIds: [], path, Size: 1_000, Container: "matroska", Streams: [], UnitIds: [_work], LandedAt: landedAt)));
        return id;
    }

    private async Task InScopeAsync(Func<ILibraryCommands, Task> act)
    {
        await using var scope = _provider.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<ILibraryCommands>());
    }

    private async Task<MediaAssetState> StateOfAsync(Guid assetId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId)))!.Asset.State;
    }

    private async Task<List<TEvent>> PublishedAsync<TEvent>(string eventType)
    {
        await using var scope = _provider.CreateAsyncScope();
        var serializer = scope.ServiceProvider.GetRequiredService<IMessageSerializer>();
        var payloads = await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Outbox.AsNoTracking()
            .Where(message => message.EventType == eventType)
            .Select(message => message.Payload)
            .ToListAsync();
        return [.. payloads.Select(payload => (TEvent)serializer.Deserialize(payload, typeof(TEvent)))];
    }
}
