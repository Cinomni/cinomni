using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// Nothing lands late and nothing lands twice: an import whose goal moved on stops, and a file whose content
/// the library already has is not registered again.
/// </summary>
public sealed class LateImportTests : IAsyncLifetime
{
    private readonly FakeDownloads _downloads = new();
    private ImportScenario _scenario = null!;

    public async Task InitializeAsync() => _scenario = await ImportScenario.CreateAsync(
        "cinomni_test_import_late", services => services.AddSingleton<IDownloadQuery>(_downloads));

    public async Task DisposeAsync() => await _scenario.DisposeAsync();

    public enum End
    {
        AttemptFailed,
        Succeeded,
        Cancelled,
    }

    [Theory]
    [InlineData(End.AttemptFailed)]
    [InlineData(End.Succeeded)]
    [InlineData(End.Cancelled)]
    public async Task An_import_that_was_waiting_does_not_land_once_its_attempt_is_over(End end)
    {
        // Arrange
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 10;
        await _scenario.FinishAsync(download);

        // Act — the goal ends some other way, and then there is room.
        await EndAsync(end, download);
        await _scenario.DrainAsync();
        _scenario.Storage.Free[StorageArea.Library] = long.MaxValue / 2;
        await _scenario.PassAsync(TimeSpan.FromHours(2));

        // Assert — it stopped, it says why, and a person can still ask for it.
        var job = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Unmatched, job.State);
        Assert.Equal(ImportReasons.GoalMovedOn, job.Failure!.Code);
        Assert.Contains(ImportAction.Retry, job.Actions);
        Assert.Empty(_scenario.Files.Linked);
        Assert.Empty(_scenario.Events<ImportFailed>());
        Assert.Empty(_scenario.Events<MediaAvailable>());
    }

    [Fact]
    public async Task An_attempt_that_ended_before_its_download_finished_is_not_imported_either()
    {
        // The news can come first: the goal was met while the torrent still had an hour to go.
        var download = await _scenario.FilmArrivesAsync();
        await EndAsync(End.Succeeded, download);
        await _scenario.DrainAsync();

        await _scenario.FinishAsync(download);

        Assert.Equal(ImportReasons.GoalMovedOn, (await _scenario.SummaryAsync(download)).Failure!.Code);
        Assert.Empty(_scenario.Files.Linked);
    }

    [Fact]
    public async Task The_same_news_twice_and_news_from_before_attempts_were_named_change_nothing_more()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 10;
        await _scenario.FinishAsync(download);
        var command = new StandDownImportsCommand(download.IntentId, AttemptId: null, _scenario.Clock.Now);

        await _scenario.EnqueueAsync(command);
        await _scenario.EnqueueAsync(command);
        await _scenario.EnqueueAsync(command with { AttemptId = download.AttemptId });
        await _scenario.DrainAsync();

        var job = await _scenario.JobAsync(download);
        Assert.Equal(ImportReasons.GoalMovedOn, job.ReasonCode);
        Assert.Single(job.History, h => h.Trigger == "GoalMovedOn");
    }

    [Fact]
    public async Task A_later_goal_is_not_stopped_by_old_news_about_an_earlier_attempt()
    {
        var download = await _scenario.FilmArrivesAsync();
        await _scenario.EnqueueAsync(
            new StandDownImportsCommand(download.IntentId, AttemptId: null, _scenario.Clock.Now.AddMinutes(-5)));
        await _scenario.EnqueueAsync(new StandDownImportsCommand(download.IntentId, Uuid7.New(), _scenario.Clock.Now));

        await _scenario.FinishAsync(download);

        Assert.Equal(ImportJobState.Registered, (await _scenario.SummaryAsync(download)).State);
    }

    [Fact]
    public async Task A_download_two_goals_share_lands_for_the_one_that_still_waits()
    {
        // Arrange — one torrent, two goals; the one the import was opened for ends.
        var download = await _scenario.FilmArrivesAsync();
        var (otherIntent, otherAttempt) = (Uuid7.New(), Uuid7.New());
        _downloads.Serve(download.DownloadTaskId, (download.IntentId, download.AttemptId), (otherIntent, otherAttempt));
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 10;
        await _scenario.FinishAsync(download);
        await _scenario.EnqueueAsync(new StandDownImportsCommand(download.IntentId, download.AttemptId, _scenario.Clock.Now));
        await _scenario.DrainAsync();
        Assert.Equal(ImportJobState.Pending, (await _scenario.SummaryAsync(download)).State);

        // Act — with room it lands, for the other goal.
        _scenario.Storage.Free[StorageArea.Library] = long.MaxValue / 2;
        await _scenario.PassAsync(TimeSpan.FromMinutes(5));

        Assert.Equal(ImportJobState.Registered, (await _scenario.SummaryAsync(download)).State);
    }

    [Fact]
    public async Task A_download_two_goals_share_stops_when_both_have_moved_on()
    {
        var download = await _scenario.FilmArrivesAsync();
        var (otherIntent, otherAttempt) = (Uuid7.New(), Uuid7.New());
        _downloads.Serve(download.DownloadTaskId, (download.IntentId, download.AttemptId), (otherIntent, otherAttempt));
        await _scenario.EnqueueAsync(new StandDownImportsCommand(otherIntent, otherAttempt, _scenario.Clock.Now));
        await _scenario.EnqueueAsync(new StandDownImportsCommand(download.IntentId, download.AttemptId, _scenario.Clock.Now));

        await _scenario.FinishAsync(download);

        Assert.Equal(ImportReasons.GoalMovedOn, (await _scenario.SummaryAsync(download)).Failure!.Code);
    }

    [Fact]
    public async Task Attempts_that_ended_long_ago_are_forgotten()
    {
        await _scenario.EnqueueAsync(new StandDownImportsCommand(Uuid7.New(), Uuid7.New(), _scenario.Clock.Now));
        await _scenario.DrainAsync();
        Assert.Equal(1, await RememberedAsync());

        await _scenario.PassAsync(StoodDownAttempt.KeptFor + TimeSpan.FromDays(1));

        Assert.Equal(0, await RememberedAsync());
    }

    [Fact]
    public async Task Content_the_library_already_has_is_not_registered_again()
    {
        // Arrange — the same bytes, downloaded a second time for a second goal of the same film.
        var first = await _scenario.FilmArrivesAsync("Movie.2024", fingerprint: "same");
        await _scenario.FinishAsync(first);
        var again = await _scenario.GoalAsync(first.WorkId, $"{ImportScenario.StagingRoot}/Movie.2024.REPOST");
        var path = $"{again.ContentPath}/Movie.2024.repost.mkv";
        _scenario.Files.SeedContent(again.ContentPath, new ImportFileEntry(path, ImportScenario.FileSize));
        _scenario.Files.SetFingerprint(path, "same");

        // Act
        await _scenario.FinishAsync(again);

        // Assert — the goal is met by the copy there is; nothing was linked, set aside or announced.
        var job = await _scenario.JobAsync(again);
        var asset = Assert.Single(_scenario.Events<MediaAvailable>()).AssetId;
        Assert.Equal(ImportJobState.Registered, job.State);
        var match = Assert.Single(job.Matches);
        Assert.Equal((ImportFileMatchState.AlreadyRegistered, (Guid?)asset), (match.State, match.DuplicateOfAssetId));
        Assert.Single(_scenario.Files.Linked);
        Assert.Empty(_scenario.Files.Moved);
        Assert.Equal(asset, _scenario.Events<ImportCompleted>()[^1].AssetId);
        Assert.Equal(IntentState.Available, await _scenario.GoalStateAsync(again));
    }

    [Fact]
    public async Task Content_whose_library_copy_is_gone_is_imported_again()
    {
        var first = await _scenario.FilmArrivesAsync("Movie.2024", fingerprint: "same");
        await _scenario.FinishAsync(first);
        await _scenario.Files.DeleteAsync(Assert.Single(_scenario.Files.Linked).To);
        var again = await _scenario.GoalAsync(first.WorkId, $"{ImportScenario.StagingRoot}/Movie.2024.REPOST");
        var path = $"{again.ContentPath}/Movie.2024.repost.mkv";
        _scenario.Files.SeedContent(again.ContentPath, new ImportFileEntry(path, ImportScenario.FileSize));
        _scenario.Files.SetFingerprint(path, "same");

        await _scenario.FinishAsync(again);

        Assert.Equal(2, _scenario.Files.Linked.Count);
        Assert.Equal(ImportFileMatchState.Registered, Assert.Single((await _scenario.JobAsync(again)).Matches).State);
    }

    [Fact]
    public async Task The_same_fingerprint_over_other_bytes_is_another_file()
    {
        // The fingerprint covers part of a large file, so a match only says which files to compare.
        var first = await _scenario.FilmArrivesAsync("Movie.2024", fingerprint: "same");
        await _scenario.FinishAsync(first);
        var landed = Assert.Single(_scenario.Files.Linked).To;
        _scenario.Files.SetFingerprint(landed, "other bytes");
        var again = await _scenario.GoalAsync(first.WorkId, $"{ImportScenario.StagingRoot}/Movie.2024.REPOST");
        var path = $"{again.ContentPath}/Movie.2024.repost.mkv";
        _scenario.Files.SeedContent(again.ContentPath, new ImportFileEntry(path, ImportScenario.FileSize));
        _scenario.Files.SetFingerprint(path, "same");

        await _scenario.FinishAsync(again);

        Assert.Equal(2, _scenario.Events<MediaAvailable>().Count);
    }

    private Task<int> RememberedAsync() => _scenario.InScopeAsync(services =>
        services.GetRequiredService<ImportDbContext>().StoodDownAttempts.CountAsync());

    private Task EndAsync(End end, ArrivedDownload download) => end switch
    {
        End.AttemptFailed => _scenario.DeliverAsync(new AcquisitionAttemptFailed(
            download.IntentId, download.TargetId, download.AttemptId, "g1", "failed")),
        End.Succeeded => _scenario.DeliverAsync(new AcquisitionSucceeded(download.IntentId, download.WorkId, download.AttemptId)),
        _ => _scenario.DeliverAsync(new AcquisitionCancelled(
            download.IntentId, download.WorkId, DeleteFiles: false, download.AttemptId)),
    };

    /// <summary>What Downloads says about which goals each download serves.</summary>
    private sealed class FakeDownloads : IDownloadQuery
    {
        private readonly Dictionary<Guid, (Guid IntentId, Guid AttemptId)[]> _served = [];

        public void Serve(Guid downloadTaskId, params (Guid IntentId, Guid AttemptId)[] goals) => _served[downloadTaskId] = goals;

        public Task<DownloadTaskDetail?> GetAsync(DownloadTaskId id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_served.TryGetValue(id.Value, out var goals)
                ? new DownloadTaskDetail(
                    new DownloadTaskSummary(
                        id, "hash", "name", DownloadState.Seeding, 1, 0, 0, 0, 0, IntentIds: [.. goals.Select(g => g.IntentId)]),
                    [],
                    [])
                : null);

        public Task<IReadOnlyList<AttemptDownload>> FindByAttemptsAsync(
            IReadOnlyCollection<Guid> attemptIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AttemptDownload>>(
            [
                .. from task in _served
                   from goal in task.Value
                   where attemptIds.Contains(goal.AttemptId)
                   select new AttemptDownload(goal.AttemptId, AttemptDownloadStatus.Completed, task.Key, null),
            ]);

        public Task<IReadOnlyList<DownloadTaskSummary>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DownloadTaskSummary>>([]);

        public Task<IReadOnlyList<DownloadTaskSummary>> ListActiveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DownloadTaskSummary>>([]);

        public Task<TunnelEgressStatus> GetTunnelStatusAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Import never asks about the tunnel.");

        public Task<IReadOnlyList<WaitingDownloadSummary>> ListWaitingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WaitingDownloadSummary>>([]);
    }
}
