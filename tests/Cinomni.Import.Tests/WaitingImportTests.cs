using Cinomni.Acquisition.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Import.Tests;

/// <summary>
/// An import that cannot run because of something outside it — a disk that is away or full, an analyser that
/// does not run — waits, says for what, and goes on by itself, without a restart and without costing its
/// goal the release.
/// </summary>
public sealed class WaitingImportTests : IAsyncLifetime
{
    private ImportScenario _scenario = null!;

    public async Task InitializeAsync() => _scenario = await ImportScenario.CreateAsync("cinomni_test_import_waiting");

    public async Task DisposeAsync() => await _scenario.DisposeAsync();

    public static TheoryData<string, string> Disks => new()
    {
        { "library away", ImportReasons.LibraryUnavailable },
        { "library known to be away by the guard", ImportReasons.LibraryUnavailable },
        { "staging away", ImportReasons.StagingUnavailable },
        { "staging not mounted, its empty mount point showing", ImportReasons.StagingUnavailable },
        { "library full", ImportReasons.StorageLow },
    };

    [Theory]
    [MemberData(nameof(Disks))]
    public async Task A_disk_that_goes_away_or_fills_up_puts_the_import_off_until_it_is_back(string what, string code)
    {
        // Arrange — another title is already in the library, so an empty library folder means something.
        await _scenario.FinishAsync(await _scenario.FilmArrivesAsync("Earlier.2020"));
        var linkedBefore = _scenario.Files.Linked.Count;
        var download = await _scenario.FilmArrivesAsync();
        Break(what);

        // Act
        await _scenario.FinishAsync(download);

        // Assert — nothing was touched, and the wait says what it is for and when it ends.
        var waiting = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Pending, waiting.State);
        Assert.Equal((code, FailureClass.Environment), (waiting.Failure!.Code, waiting.Failure.Class));
        Assert.Equal(_scenario.Clock.Now, waiting.WaitingSince!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(_scenario.Clock.Now.AddMinutes(1), waiting.NextAttemptAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(linkedBefore, _scenario.Files.Linked.Count);
        Assert.Empty(_scenario.Events<ImportFailed>());
        Assert.Equal(IntentState.Importing, await _scenario.GoalStateAsync(download));

        // Before its time it is left alone; still broken, it waits longer.
        await _scenario.PassAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, (await _scenario.SummaryAsync(download)).Deferrals);
        await _scenario.PassAsync(TimeSpan.FromSeconds(31));
        var longer = await _scenario.SummaryAsync(download);
        Assert.Equal(2, longer.Deferrals);
        Assert.Equal(_scenario.Clock.Now.AddMinutes(2), longer.NextAttemptAt!.Value, TimeSpan.FromMilliseconds(1));

        // Fixed, it imports with the next round. Nothing was restarted and nobody asked.
        Repair();
        await _scenario.PassAsync(TimeSpan.FromMinutes(2));

        var done = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Registered, done.State);
        Assert.Null(done.Failure);
        Assert.Null(done.NextAttemptAt);
        Assert.Equal(IntentState.Available, await _scenario.GoalStateAsync(download));
        Assert.Single(_scenario.Events<MediaAvailable>(), m => m.WorkId == download.WorkId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_empty_mount_point_is_never_taken_for_the_library_however_long_it_shows(bool isAskedForByHand)
    {
        // Nothing was ever imported, and there is no title: only the library's mark says that it is not there.
        var download = await _scenario.FilmArrivesAsync();
        Break("library not mounted, its empty mount point showing");
        await _scenario.FinishAsync(download);

        for (var round = 0; round < ImportJob.MaxDeferrals + 5; round++)
        {
            await _scenario.PassAsync(TimeSpan.FromHours(1));
        }

        if (isAskedForByHand)
        {
            var id = (await _scenario.JobAsync(download)).Id;
            await _scenario.AskAsync(actions => actions.RequestRetryAsync(id, Guid.NewGuid()));
            await _scenario.DrainAsync();
        }

        var waiting = await _scenario.JobAsync(download);
        Assert.Equal((ImportJobState.Pending, ImportReasons.LibraryNotRecognised, 0), (waiting.State, waiting.ReasonCode, waiting.Deferrals));
        Assert.Empty(_scenario.Files.Linked);
        Assert.Empty(_scenario.Events<ImportFailed>());

        Repair();
        await _scenario.PassAsync(TimeSpan.FromMinutes(10));

        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);
        Assert.Single(_scenario.Files.Linked);
        Assert.Single(_scenario.Events<MediaAvailable>());
    }

    [Fact]
    public async Task The_wait_grows_to_an_hour_and_the_history_tells_it_once()
    {
        var download = await _scenario.FilmArrivesAsync();
        Break("library away");
        await _scenario.FinishAsync(download);

        for (var round = 0; round < 12; round++)
        {
            await _scenario.PassAsync(TimeSpan.FromHours(1));
        }

        var job = await _scenario.JobAsync(download);
        Assert.Equal(13, job.Deferrals);
        Assert.Equal(_scenario.Clock.Now.AddHours(1), job.NextAttemptAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Single(job.History, h => h.Trigger == "Deferred");
        Assert.Empty(_scenario.Events<ImportFailed>());
    }

    [Fact]
    public async Task An_import_that_waits_for_over_a_week_ends_for_a_person_and_its_goal_hears_of_it_once()
    {
        var download = await _scenario.FilmArrivesAsync();
        Break("library away");
        await _scenario.FinishAsync(download);

        for (var round = 0; round < ImportJob.MaxDeferrals + 5; round++)
        {
            await _scenario.PassAsync(TimeSpan.FromHours(1));
        }

        var job = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Unmatched, job.State);
        Assert.Equal((ImportReasons.LibraryUnavailable, FailureClass.Environment), (job.Failure!.Code, job.Failure.Class));
        Assert.Equal([ImportAction.Retry, ImportAction.Discard], job.Actions);
        var told = Assert.Single(_scenario.Events<ImportFailed>());
        Assert.Equal((nameof(FailureClass.Environment), ImportReasons.LibraryUnavailable), (told.FailureClass, told.Code));
        Assert.NotEqual(IntentState.Importing, await _scenario.GoalStateAsync(download));
    }

    [Fact]
    public async Task A_hard_link_lands_on_a_library_disk_below_its_floor()
    {
        // Arrange — the library disk is below its floor, and the download is on the same disk.
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Storage.Free[StorageArea.Library] = 10;

        // Act
        await _scenario.FinishAsync(download);

        // Assert — a link takes no bytes, so it is made and nothing waits.
        var done = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Registered, done.State);
        Assert.Single(_scenario.Files.Linked);
    }

    [Fact]
    public async Task A_hard_link_needs_no_room_and_a_copy_is_only_made_when_it_fits()
    {
        // Arrange — room for one more copy above the floor, and a pack of two that has to be copied.
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 2);
        var download = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.S01");
        _scenario.Files.SeedContent(
            download.ContentPath,
            new ImportFileEntry($"{download.ContentPath}/Series.S01E01.mkv", ImportScenario.FileSize),
            new ImportFileEntry($"{download.ContentPath}/Series.S01E02.mkv", ImportScenario.FileSize));
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 1000 + ImportScenario.FileSize + 500;

        // Act
        await _scenario.FinishAsync(download, episodes);

        // Assert — what fitted is in the library and playable; the rest waits for room.
        var partial = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Pending, partial.State);
        Assert.Equal(ImportReasons.StorageLow, partial.ReasonCode);
        Assert.Single(partial.Matches, m => m.State == ImportFileMatchState.Registered);
        Assert.Contains((StorageArea.Library, 2 * ImportScenario.FileSize), _scenario.Storage.Asked);
        Assert.Single(_scenario.Events<MediaAvailable>());
        Assert.Empty(_scenario.Events<ImportFailed>());

        // Act — the same free space is enough for a hard link.
        _scenario.Files.FallsBackToCopy = false;
        await _scenario.PassAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);
        Assert.Equal(2, _scenario.Events<MediaAvailable>().Count);
        Assert.Single(_scenario.Events<ImportCompleted>());
    }

    [Theory]
    [InlineData(MediaProbeOutcome.Unavailable)]
    [InlineData(MediaProbeOutcome.TimedOut)]
    internal async Task A_file_nobody_could_analyse_is_not_blamed_on_the_release(MediaProbeOutcome outcome)
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Outcome = outcome;

        await _scenario.FinishAsync(download);

        var waiting = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Pending, waiting.State);
        Assert.Equal((ImportReasons.ProbeUnavailable, FailureClass.Environment), (waiting.Failure!.Code, waiting.Failure.Class));
        Assert.Empty(_scenario.Files.Linked);

        _scenario.Probe.Outcome = null;
        await _scenario.PassAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(ImportJobState.Registered, (await _scenario.SummaryAsync(download)).State);
    }

    public static TheoryData<string> BrokenVideos => new() { "not media", "no video", "no playing time" };

    [Theory]
    [MemberData(nameof(BrokenVideos))]
    public async Task A_file_that_cannot_be_played_is_refused_and_the_release_is_to_blame(string what)
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Result = what switch
        {
            "no video" => _scenario.Probe.Result with
            {
                Streams = [.. _scenario.Probe.Result.Streams.Where(s => s.Kind != MediaStreamKind.Video)],
            },
            "no playing time" => _scenario.Probe.Result with { DurationSeconds = 0 },
            _ => MediaInfo.Empty,
        };

        await _scenario.FinishAsync(download);

        var job = await _scenario.SummaryAsync(download);
        Assert.Equal(ImportJobState.Rejected, job.State);
        Assert.Empty(_scenario.Files.Linked);
        Assert.Empty(_scenario.Events<MediaAvailable>());
        var told = Assert.Single(_scenario.Events<ImportFailed>());
        Assert.Equal((nameof(FailureClass.Release), ImportReasons.UnreadableMedia), (told.FailureClass, told.Code));
        Assert.Equal(IntentState.Searching, await _scenario.GoalStateAsync(download));
    }

    [Fact]
    public async Task One_damaged_episode_does_not_keep_the_rest_of_the_season_out()
    {
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 2);
        var download = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.S01");
        _scenario.Files.SeedContent(
            download.ContentPath,
            new ImportFileEntry($"{download.ContentPath}/Series.S01E01.mkv", ImportScenario.FileSize),
            new ImportFileEntry($"{download.ContentPath}/Series.S01E02.mkv", ImportScenario.FileSize));
        _scenario.Probe.FailForFile("Series.S01E02.mkv");

        await _scenario.FinishAsync(download, episodes);

        var job = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Registered, job.State);
        var damaged = Assert.Single(job.Matches, m => m.State == ImportFileMatchState.Failed);
        Assert.Equal(ImportReasons.UnreadableMedia, damaged.ReasonCode);
        Assert.Equal([episodes[0]], Assert.Single(_scenario.Events<ImportCompleted>()).UnitIds!);
    }

    [Fact]
    public async Task Files_that_are_really_gone_end_the_import_after_an_hour_instead_of_a_week()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.RemoveContent(download.ContentPath);

        await _scenario.FinishAsync(download);
        Assert.Equal(ImportReasons.StagedFilesGone, (await _scenario.SummaryAsync(download)).Failure!.Code);
        for (var round = 0; round < 7; round++)
        {
            await _scenario.PassAsync(TimeSpan.FromHours(1));
        }

        Assert.Equal(ImportJobState.Unmatched, (await _scenario.SummaryAsync(download)).State);
        Assert.Equal(ImportReasons.StagedFilesGone, Assert.Single(_scenario.Events<ImportFailed>()).Code);
        Assert.NotEqual(IntentState.Importing, await _scenario.GoalStateAsync(download));
    }

    [Fact]
    public async Task A_copy_set_aside_for_a_replacement_that_does_not_land_goes_back_to_its_place()
    {
        // Arrange — an episode in the library, and a better copy of it that has to be copied over.
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 1);
        var first = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.S01E01.720p");
        _scenario.Files.SeedContent(
            first.ContentPath, new ImportFileEntry($"{first.ContentPath}/Series.S01E01.720p.mkv", ImportScenario.FileSize));
        await _scenario.FinishAsync(first, episodes);
        var inPlace = Assert.Single(_scenario.Files.Linked).To;
        var better = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.S01E01.1080p");
        _scenario.Files.SeedContent(
            better.ContentPath, new ImportFileEntry($"{better.ContentPath}/Series.S01E01.1080p.mkv", 2 * ImportScenario.FileSize));
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 1000 + ImportScenario.FileSize;

        // Act
        await _scenario.FinishAsync(better, episodes);

        // Assert — the household keeps watching the copy it had while the better one waits for room.
        Assert.Equal(ImportReasons.StorageLow, (await _scenario.JobAsync(better)).ReasonCode);
        Assert.Equal(ImportScenario.FileSize, _scenario.Files.GetSize(inPlace));

        _scenario.Storage.Free[StorageArea.Library] = long.MaxValue / 2;
        await _scenario.PassAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(better)).State);
        Assert.Equal(2 * ImportScenario.FileSize, _scenario.Files.GetSize(inPlace));
        Assert.Equal(ImportScenario.FileSize, _scenario.Files.GetSize(_scenario.Files.Moved[^1].To));
    }

    [Fact]
    public async Task A_command_that_spent_its_tries_leaves_an_import_that_waits_and_not_one_nobody_has()
    {
        // Arrange — the job of a download whose hand-off failed five times before it opened one.
        var download = await _scenario.FilmArrivesAsync();
        var command = new ProcessCompletedDownloadCommand(
            download.DownloadTaskId, download.IntentId, download.AttemptId, download.WorkId, download.TargetId, download.ContentPath);

        // Act — told twice, as a notice may be.
        await _scenario.InScopeAsync(services => services
            .GetRequiredService<ICommandExhaustedHandler<ProcessCompletedDownloadCommand>>()
            .HandleExhaustedAsync(command));

        // Assert
        var waiting = await _scenario.JobAsync(download);
        Assert.Equal((ImportJobState.Pending, ImportReasons.ProcessingFailed), (waiting.State, waiting.ReasonCode));
        await _scenario.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);

        await _scenario.InScopeAsync(services => services
            .GetRequiredService<ICommandExhaustedHandler<ProcessCompletedDownloadCommand>>()
            .HandleExhaustedAsync(command));
        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);
    }

    [Fact]
    public async Task An_import_that_always_fails_ends_for_a_person_and_its_goal_is_told()
    {
        var download = await _scenario.FilmArrivesAsync();
        Break("library full");
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);

        for (var time = 0; time < ImportJob.MaxRecoveryAttempts; time++)
        {
            await _scenario.InScopeAsync(services => services
                .GetRequiredService<ICommandExhaustedHandler<RetryImportJobCommand>>()
                .HandleExhaustedAsync(new RetryImportJobCommand(job.Id)));
        }

        await _scenario.DrainAsync();
        var ended = await _scenario.JobAsync(download);
        Assert.Equal((ImportJobState.Unmatched, ImportReasons.ProcessingFailed), (ended.State, ended.ReasonCode));
        Assert.Equal(nameof(FailureClass.Environment), Assert.Single(_scenario.Events<ImportFailed>()).FailureClass);
        Assert.NotEqual(IntentState.Importing, await _scenario.GoalStateAsync(download));
    }

    [Fact]
    public async Task A_job_whose_worker_disappeared_is_handed_out_again_once()
    {
        // Arrange — a job that was opened and never driven, as a process that died leaves it, and two
        // rounds that look for it at the same moment.
        var download = await _scenario.FilmArrivesAsync();
        await _scenario.InScopeAsync(async services =>
        {
            var imports = services.GetRequiredService<ImportDbContext>();
            imports.Jobs.Add(ImportJob.Create(
                download.DownloadTaskId, download.IntentId, download.AttemptId, download.WorkId, download.TargetId,
                download.ContentPath, _scenario.Clock.Now));
            await imports.SaveChangesAsync();
        });

        await _scenario.PassAsync(ImportJob.HandOutLease - TimeSpan.FromMinutes(1));
        Assert.Equal(ImportJobState.Pending, (await _scenario.JobAsync(download)).State);

        _scenario.Clock.Now += TimeSpan.FromMinutes(1);
        await _scenario.EnqueueAsync(new RedriveDueImportsCommand());
        await _scenario.EnqueueAsync(new RedriveDueImportsCommand());
        await _scenario.DrainAsync();

        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);
        Assert.Equal(1, await _scenario.CommandsAsync(ImportCommandNames.RetryImportJob));
        Assert.Single(_scenario.Files.Linked);
    }

    [Fact]
    public async Task A_restart_does_not_count_against_an_import_that_was_only_waiting()
    {
        var download = await _scenario.FilmArrivesAsync();
        Break("staging away");
        await _scenario.FinishAsync(download);
        await _scenario.PassAsync(TimeSpan.FromHours(1));

        for (var restart = 0; restart < ImportJob.MaxRecoveryAttempts + 1; restart++)
        {
            await _scenario.InScopeAsync(services => services.GetRequiredService<ImportRecovery>().RecoverAsync());
        }

        // Still waiting, and looked at with the very next round: the restart may have been the repair.
        var job = await _scenario.JobAsync(download);
        Assert.Equal((ImportJobState.Pending, 0), (job.State, job.RecoveryAttempts));
        Repair();
        await _scenario.RunScheduledRoundAsync();
        Assert.Equal(ImportJobState.Registered, (await _scenario.JobAsync(download)).State);
    }

    private void Break(string what)
    {
        switch (what)
        {
            case "library away":
                _scenario.Files.MissingRoots.Add(ImportScenario.LibraryRoot);
                break;
            case "library not mounted, its empty mount point showing":
                _scenario.Files.EmptyRoots.Add(ImportScenario.LibraryRoot);
                break;
            case "library known to be away by the guard":
                _scenario.Storage.Free[StorageArea.Library] = null;
                break;
            case "staging away":
                _scenario.Files.MissingRoots.Add(ImportScenario.StagingRoot);
                break;
            case "staging not mounted, its empty mount point showing":
                _scenario.Files.EmptyRoots.Add(ImportScenario.StagingRoot);
                break;
            case "library full":
                _scenario.Files.FallsBackToCopy = true;
                _scenario.Storage.Free[StorageArea.Library] = 10;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
    }

    private void Repair()
    {
        _scenario.Files.MissingRoots.Clear();
        _scenario.Files.EmptyRoots.Clear();
        _scenario.Storage.Free[StorageArea.Library] = long.MaxValue / 2;
    }
}
