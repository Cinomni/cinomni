using Cinomni.Acquisition.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Storage;

namespace Cinomni.Import.Tests;

/// <summary>
/// What an administrator can do with an import that did not finish: retry it, say what its files are, or
/// discard it. Always the same job, once per click, and written down with who did it.
/// </summary>
public sealed class ImportActionTests : IAsyncLifetime
{
    private static readonly Guid Admin = Uuid7.New();

    private ImportScenario _scenario = null!;

    public async Task InitializeAsync() => _scenario = await ImportScenario.CreateAsync("cinomni_test_import_actions");

    public async Task DisposeAsync() => await _scenario.DisposeAsync();

    // -- retry -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_retry_reopens_the_same_job_even_though_its_goal_moved_on()
    {
        // Arrange — an import that ended because the file was no video, after which the goal moved on.
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var refused = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Rejected, refused.State);

        // Act — the file was repaired by hand, and an administrator asks again.
        _scenario.Probe.Fail = false;
        var result = await _scenario.AskAsync(actions => actions.RequestRetryAsync(refused.Id, Admin));
        await _scenario.DrainAsync();

        // Assert
        Assert.True(result.IsSuccess);
        var done = await _scenario.JobAsync(download);
        Assert.Equal((refused.Id, ImportJobState.Registered), (done.Id, done.State));
        Assert.Single(done.History, h => h.Trigger == ImportJob.RetriedByHand);
        Assert.Equal(IntentState.Available, await _scenario.GoalStateAsync(download));
        var audited = Assert.Single(await _scenario.AuditAsync());
        Assert.Equal(
            ("import.retried", (Guid?)Admin, refused.Id.ToString(), ImportReasons.UnreadableMedia),
            (audited.Action, audited.ActorId, audited.SubjectId, audited.Detail));
    }

    [Fact]
    public async Task A_double_click_is_one_retry_and_one_line_in_the_activity()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);

        Assert.True((await _scenario.AskAsync(a => a.RequestRetryAsync(job.Id, Admin))).IsSuccess);
        Assert.True((await _scenario.AskAsync(a => a.RequestRetryAsync(job.Id, Admin))).IsSuccess);
        _scenario.Clock.Now += TimeSpan.FromSeconds(1);
        await _scenario.DrainAsync();

        Assert.Single((await _scenario.JobAsync(download)).History, h => h.Trigger == ImportJob.RetriedByHand);
        Assert.Single(await _scenario.AuditAsync());

        // Asked again once it failed again, it is a retry of its own.
        Assert.True((await _scenario.AskAsync(a => a.RequestRetryAsync(job.Id, Admin))).IsSuccess);
        await _scenario.DrainAsync();
        Assert.Equal(2, (await _scenario.JobAsync(download)).History.Count(h => h.Trigger == ImportJob.RetriedByHand));
    }

    [Fact]
    public async Task A_retry_ends_a_wait_early()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.FallsBackToCopy = true;
        _scenario.Storage.Free[StorageArea.Library] = 10;
        await _scenario.FinishAsync(download);
        await _scenario.PassAsync(TimeSpan.FromHours(1));
        _scenario.Storage.Free[StorageArea.Library] = long.MaxValue / 2;

        await _scenario.AskAsync(async a => await a.RequestRetryAsync((await _scenario.JobAsync(download)).Id, Admin));
        await _scenario.DrainAsync();

        Assert.Equal(ImportJobState.Registered, (await _scenario.SummaryAsync(download)).State);
    }

    [Fact]
    public async Task A_retry_waits_for_the_disk_like_anything_else()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.MissingRoots.Add(ImportScenario.LibraryRoot);
        await _scenario.FinishAsync(download);

        await _scenario.AskAsync(async a => await a.RequestRetryAsync((await _scenario.JobAsync(download)).Id, Admin));
        await _scenario.DrainAsync();

        var job = await _scenario.SummaryAsync(download);
        Assert.Equal((ImportJobState.Pending, 1), (job.State, job.Deferrals));
        Assert.Equal(ImportReasons.LibraryUnavailable, job.Failure!.Code);
    }

    // -- rematch ---------------------------------------------------------------------------------

    [Fact]
    public async Task Saying_which_episodes_the_files_are_imports_them_as_that()
    {
        // Arrange — two files whose names say nothing.
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 4);
        var download = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.extras");
        _scenario.Files.SeedContent(
            download.ContentPath,
            new ImportFileEntry($"{download.ContentPath}/part one.mkv", ImportScenario.FileSize),
            new ImportFileEntry($"{download.ContentPath}/part two.mkv", ImportScenario.FileSize));
        await _scenario.FinishAsync(download, episodes);
        var lost = await _scenario.JobAsync(download);
        Assert.Contains(ImportAction.Rematch, (await _scenario.SummaryAsync(download)).Actions);

        // Act — the second file is a double episode.
        var result = await _scenario.AskAsync(a => a.RequestRematchAsync(
            lost.Id,
            [new RematchedFile(0, [episodes[2]]), new RematchedFile(1, [episodes[1], episodes[0]])],
            Admin));
        await _scenario.DrainAsync();

        // Assert — the units, the numbers and the names on disk are the ones chosen.
        Assert.True(result.IsSuccess);
        var done = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Registered, done.State);
        var media = _scenario.Events<MediaAvailable>();
        Assert.Equal([3], Assert.Single(media, m => m.UnitIds!.Count == 1).EpisodeNumbers!);
        var pair = Assert.Single(media, m => m.UnitIds!.Count == 2);
        Assert.Equal([1, 2], pair.EpisodeNumbers!);
        Assert.Contains("S01E01-E02", pair.FullPath);
        Assert.Equal("files=2; units=3", Assert.Single(await _scenario.AuditAsync()).Detail);
    }

    [Fact]
    public async Task A_finished_import_can_still_take_the_file_it_left_out()
    {
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 2);
        var download = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.S01");
        _scenario.Files.SeedContent(
            download.ContentPath,
            new ImportFileEntry($"{download.ContentPath}/Series.S01E01.mkv", ImportScenario.FileSize),
            new ImportFileEntry($"{download.ContentPath}/the last one.mkv", ImportScenario.FileSize));
        await _scenario.FinishAsync(download, episodes);
        var job = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Registered, job.State);
        Assert.Equal([ImportAction.Rematch], (await _scenario.SummaryAsync(download)).Actions);
        var left = Assert.Single(job.Matches, m => m.State == ImportFileMatchState.Unresolved);

        await _scenario.AskAsync(a => a.RequestRematchAsync(job.Id, [new RematchedFile(left.Seq, [episodes[1]])], Admin));
        await _scenario.DrainAsync();

        // One more asset; the episode that was there is neither landed nor announced again.
        Assert.Equal(2, _scenario.Files.Linked.Count);
        Assert.Equal([1, 2], _scenario.Events<MediaAvailable>().SelectMany(m => m.EpisodeNumbers!).Order());
        Assert.Empty((await _scenario.SummaryAsync(download)).Actions);
    }

    public static TheoryData<string, string> WrongChoices => new()
    {
        { "nothing", "import.no_files" },
        { "a file it does not have", "import.unknown_file" },
        { "one file twice", "import.unknown_file" },
        { "a file without units", "import.invalid_units" },
        { "one episode for two files", "import.repeated_units" },
        { "somebody else's episode", "import.invalid_units" },
        { "the series itself", "import.invalid_units" },
    };

    [Theory]
    [MemberData(nameof(WrongChoices))]
    public async Task A_choice_that_makes_no_sense_is_refused_and_leaves_no_trace(string choice, string code)
    {
        var (workId, episodes) = _scenario.Catalog.SeedSeries("Series", 2020, 1, 2);
        var (_, strangers) = _scenario.Catalog.SeedSeries("Another", 2021, 1, 1);
        var download = await _scenario.GoalAsync(workId, $"{ImportScenario.StagingRoot}/Series.extras");
        _scenario.Files.SeedContent(
            download.ContentPath,
            new ImportFileEntry($"{download.ContentPath}/part one.mkv", ImportScenario.FileSize),
            new ImportFileEntry($"{download.ContentPath}/part two.mkv", ImportScenario.FileSize));
        await _scenario.FinishAsync(download, episodes);
        var job = await _scenario.JobAsync(download);
        RematchedFile[] files = choice switch
        {
            "nothing" => [],
            "a file it does not have" => [new(7, [episodes[0]])],
            "one file twice" => [new(0, [episodes[0]]), new(0, [episodes[1]])],
            "a file without units" => [new(0, [])],
            "one episode for two files" => [new(0, [episodes[0]]), new(1, [episodes[0]])],
            "somebody else's episode" => [new(0, [strangers[0]])],
            _ => [new(0, [workId])],
        };

        var result = await _scenario.AskAsync(a => a.RequestRematchAsync(job.Id, files, Admin));

        Assert.Equal(code, result.Error.Code);
        Assert.Empty(await _scenario.AuditAsync());
        Assert.Equal(0, await _scenario.CommandsAsync(ImportCommandNames.RematchImport));
    }

    // -- discard ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discarding_a_waiting_import_ends_it_and_blames_nobody(bool deleteFiles)
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Files.MissingRoots.Add(ImportScenario.LibraryRoot);
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);

        await _scenario.AskAsync(a => a.RequestDiscardAsync(job.Id, deleteFiles, Admin));
        await _scenario.DrainAsync();
        _scenario.Files.MissingRoots.Clear();
        await _scenario.PassAsync(TimeSpan.FromHours(2));

        // The goal is told it was a person, so the release is neither excluded nor counted.
        var ended = await _scenario.SummaryAsync(download);
        Assert.Equal((ImportJobState.Rejected, ImportReasons.Discarded), (ended.State, ended.Failure!.Code));
        Assert.Equal(nameof(FailureClass.Manual), Assert.Single(_scenario.Events<ImportFailed>()).FailureClass);
        Assert.Empty(_scenario.Files.Linked);

        // Whoever owns the files is only told when they are to go, and then there is nothing left to do.
        Assert.Equal(deleteFiles ? 1 : 0, _scenario.Events<ImportDiscarded>().Count);
        Assert.Equal(deleteFiles ? [] : [ImportAction.Retry, ImportAction.Discard], await ActionsAsync());
        Assert.Equal(
            deleteFiles ? "files=deleted" : "files=kept", Assert.Single(await _scenario.AuditAsync()).Detail);

        async Task<IReadOnlyList<ImportAction>> ActionsAsync() => (await _scenario.SummaryAsync(download)).Actions;
    }

    [Fact]
    public async Task Discarding_an_import_that_had_ended_does_not_tell_its_goal_twice()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);
        Assert.Single(_scenario.Events<ImportFailed>());

        await _scenario.AskAsync(a => a.RequestDiscardAsync(job.Id, deleteFiles: false, Admin));
        await _scenario.DrainAsync();

        // The log is read in the order of its ids, which follow the clock: decisions a moment apart.
        _scenario.Clock.Now += TimeSpan.FromSeconds(1);
        await _scenario.AskAsync(a => a.RequestDiscardAsync(job.Id, deleteFiles: true, Admin));
        await _scenario.DrainAsync();

        // Kept first and deleted later is one import and two decisions.
        Assert.Single(_scenario.Events<ImportFailed>());
        Assert.Equal(job.DownloadTaskId, Assert.Single(_scenario.Events<ImportDiscarded>()).DownloadTaskId);
        Assert.Equal(["files=kept", "files=deleted"], (await _scenario.AuditAsync()).Select(a => a.Detail));
    }

    // -- refusals and redelivery -----------------------------------------------------------------

    [Fact]
    public async Task Nothing_can_be_done_with_an_import_that_is_not_there_finished_or_deleted()
    {
        var download = await _scenario.FilmArrivesAsync();
        await _scenario.FinishAsync(download);
        var finished = (await _scenario.JobAsync(download)).Id;
        var gone = await _scenario.FilmArrivesAsync("Gone.2024");
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(gone);
        var deleted = (await _scenario.JobAsync(gone)).Id;
        await _scenario.AskAsync(a => a.RequestDiscardAsync(deleted, deleteFiles: true, Admin));
        await _scenario.DrainAsync();
        var unit = new RematchedFile(0, [download.WorkId]);

        await RefusedAsync(Uuid7.New(), "import.not_found", "import.not_found");
        await RefusedAsync(finished, "import.already_imported", "import.nothing_to_rematch");
        await RefusedAsync(deleted, "import.files_deleted", "import.files_deleted");
        Assert.Single(await _scenario.AuditAsync());

        async Task RefusedAsync(Guid id, string code, string rematchCode)
        {
            Assert.Equal(code, (await _scenario.AskAsync(a => a.RequestRetryAsync(id, Admin))).Error.Code);
            Assert.Equal(code, (await _scenario.AskAsync(a => a.RequestDiscardAsync(id, true, Admin))).Error.Code);
            Assert.Equal(rematchCode, (await _scenario.AskAsync(a => a.RequestRematchAsync(id, [unit], Admin))).Error.Code);
        }
    }

    [Fact]
    public async Task An_action_delivered_twice_or_after_a_later_one_changes_nothing()
    {
        // Arrange — an import that keeps failing, retried by hand and then discarded.
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);
        var asked = _scenario.Clock.Now;
        _scenario.Clock.Now = asked.AddSeconds(1);
        var retry = new RetryImportByHandCommand(job.Id, asked);
        var rematch = new RematchImportCommand(job.Id, [new RematchedFile(0, [download.WorkId])], asked);
        var discard = new DiscardImportCommand(job.Id, DeleteFiles: true, asked.AddSeconds(2));

        // Act — each arrives twice, and the two that lost arrive again after the one that won.
        foreach (var round in new[] { 1, 2 })
        {
            await _scenario.EnqueueAsync(retry);
            await _scenario.EnqueueAsync(rematch);
            await _scenario.DrainAsync();
        }

        _scenario.Clock.Now = asked.AddSeconds(3);
        await _scenario.EnqueueAsync(discard);
        await _scenario.EnqueueAsync(discard);
        await _scenario.EnqueueAsync(retry);
        await _scenario.EnqueueAsync(rematch);
        await _scenario.DrainAsync();

        // Assert — one retry, one discard; the import stayed discarded and its files were given up once.
        var ended = await _scenario.JobAsync(download);
        Assert.Equal((ImportJobState.Rejected, true), (ended.State, ended.FilesDiscarded));
        Assert.Single(ended.History, h => h.Trigger == ImportJob.RetriedByHand);
        Assert.DoesNotContain(ended.History, h => h.Trigger == ImportJob.RematchedByHand);
        Assert.Single(ended.History, h => h.Trigger == ImportJob.DiscardedByHand);
        Assert.Single(_scenario.Events<ImportDiscarded>());
    }

    [Fact]
    public async Task Actions_are_ordered_by_when_they_were_asked_for_and_not_by_when_they_ran()
    {
        // Arrange — an import that keeps failing, with a retry asked for and a discard asked for a minute
        // later, both before the worker gets to either.
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);
        Assert.True((await _scenario.AskAsync(a => a.RequestRetryAsync(job.Id, Admin))).IsSuccess);
        _scenario.Clock.Now += TimeSpan.FromMinutes(1);
        Assert.True((await _scenario.AskAsync(a => a.RequestDiscardAsync(job.Id, deleteFiles: false, Admin))).IsSuccess);

        // Act — the worker comes much later.
        _scenario.Clock.Now += TimeSpan.FromMinutes(30);
        await _scenario.DrainAsync();

        // Assert — both were carried out in the order they were asked for, and the job ends discarded.
        var ended = await _scenario.JobAsync(download);
        Assert.Equal(ImportJobState.Rejected, ended.State);
        Assert.Equal(ImportReasons.Discarded, ended.ReasonCode);
        Assert.Single(ended.History, h => h.Trigger == ImportJob.RetriedByHand);
        Assert.Single(ended.History, h => h.Trigger == ImportJob.DiscardedByHand);
    }

    [Fact]
    public async Task A_retry_asked_for_after_a_rematch_still_waiting_is_not_dropped()
    {
        var download = await _scenario.FilmArrivesAsync();
        _scenario.Probe.Fail = true;
        await _scenario.FinishAsync(download);
        var job = await _scenario.JobAsync(download);
        await _scenario.AskAsync(a => a.RequestRematchAsync(job.Id, [new RematchedFile(0, [download.WorkId])], Admin));
        _scenario.Clock.Now += TimeSpan.FromSeconds(5);
        await _scenario.AskAsync(a => a.RequestRetryAsync(job.Id, Admin));

        _scenario.Clock.Now += TimeSpan.FromMinutes(10);
        await _scenario.DrainAsync();

        var ended = await _scenario.JobAsync(download);
        Assert.Single(ended.History, h => h.Trigger == ImportJob.RematchedByHand);
        Assert.Single(ended.History, h => h.Trigger == ImportJob.RetriedByHand);
    }
}
