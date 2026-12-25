using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Messaging;
using Cinomni.Kernel.Results;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>A scan from the moment it is asked for: one at a time, stopped on request, and picked up after a crash.</summary>
public sealed class ScanLifecycleTests : IAsyncLifetime
{
    private const int Films = 24;

    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_lifecycle", options =>
        {
            options.BatchSize = 5;
            options.MaxFiles = 30;
        });
        for (var film = 1; film <= Films; film++)
        {
            _lab.Films.Add($"{film}", TitleOf(film), 1990 + film);
            _lab.Media.Video(PathOf(film));
        }

        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task Two_requests_at_once_are_one_scan()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _lab.RequestScanAsync(_folder)));

        Assert.Single(ids.Distinct());
        await _lab.SettleAsync();
        Assert.Equal((LibraryScanState.Completed, Films), await EndOfAsync(ids[0]));

        // Once it has ended, asking again is another one.
        Assert.NotEqual(ids[0], await _lab.RequestScanAsync(_folder));
    }

    [Fact]
    public async Task A_cancelled_scan_stops_within_a_batch_and_the_next_one_does_not_repeat_its_work()
    {
        var id = await _lab.RequestScanAsync(_folder);
        _lab.Probe.OnProbe = _ =>
        {
            if (_lab.Probe.Asked.Count == 12)
            {
                Assert.True(CancelAsync(id).GetAwaiter().GetResult().IsSuccess);
            }
        };

        await _lab.SettleAsync();

        var scan = await _lab.ScanOfAsync(id);
        Assert.Equal(LibraryScanState.Cancelled, scan.State);
        Assert.NotNull(scan.FinishedAt);
        Assert.InRange(scan.Seen, 5, 15);
        Assert.Equal(scan.Seen, (await _lab.FilesAsync(_folder)).Count);
        Assert.Equal(LibraryFolderErrors.ScanFinished, (await CancelAsync(id)).Error);

        _lab.Probe.OnProbe = null;
        _lab.Probe.Forget();
        var next = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, Films, Films - scan.Seen, scan.Seen), (next.State, next.Seen, next.New, next.Unchanged));
        Assert.Equal(Films - scan.Seen, _lab.Probe.Asked.Count);
    }

    [Fact]
    public async Task A_scan_that_nobody_has_started_can_be_cancelled_too()
    {
        var id = await _lab.RequestScanAsync(_folder);

        Assert.True((await CancelAsync(id)).IsSuccess);

        Assert.Equal((LibraryScanState.Cancelled, 0), await EndOfAsync(id));
        Assert.False(await _lab.ScanStepAsync());
        Assert.Equal(LibraryFolderErrors.ScanNotFound, (await CancelAsync(Guid.NewGuid())).Error);
    }

    [Fact]
    public async Task A_scan_cut_off_in_the_middle_carries_on_where_it_was_saved()
    {
        var id = await _lab.RequestScanAsync(_folder);
        using var stop = new CancellationTokenSource();
        _lab.Probe.OnProbe = _ =>
        {
            if (_lab.Probe.Asked.Count >= 13)
            {
                stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _lab.ScanStepAsync(stop.Token));
        var halfway = await _lab.ScanOfAsync(id);
        Assert.Equal((LibraryScanState.Running, 10), (halfway.State, halfway.Seen));
        var known = await _lab.FilesAsync(_folder);

        // A process that is killed does not give its claim back, and nobody else may take it: only the
        // next start knows that whoever had it is gone.
        await _lab.WithAsync<ImportDbContext>(database => database.LibraryScans
            .ExecuteUpdateAsync(set => set.SetProperty(scan => scan.ClaimedAt, _lab.Clock.GetUtcNow())));
        Assert.False(await _lab.ScanStepAsync());

        _lab.Probe.OnProbe = null;
        _lab.Probe.Forget();
        await _lab.RestartAsync();
        await _lab.SettleAsync();

        var scan = await _lab.ScanOfAsync(id);
        Assert.Equal((LibraryScanState.Completed, Films, Films, 0), (scan.State, scan.Seen, scan.New, scan.Unchanged));
        Assert.Equal(Films - 10, _lab.Probe.Asked.Count);
        var files = await _lab.FilesAsync(_folder);
        Assert.Equal(Films, files.Count);
        Assert.All(known, before => Assert.Equal(before.AssetId, files.Single(file => file.Id == before.Id).AssetId));
    }

    [Fact]
    public async Task A_scan_that_never_gets_any_further_is_given_up_on()
    {
        var id = await _lab.RequestScanAsync(_folder);
        _lab.Probe.OnProbe = _ => throw new InvalidOperationException("Something nobody foresaw.");
        for (var attempt = 1; attempt <= LibraryScan.MaxAttempts; attempt++)
        {
            Assert.False(await _lab.ScanStepAsync());
            Assert.Equal(LibraryScanState.Running, (await _lab.ScanOfAsync(id)).State);
        }

        _lab.Probe.OnProbe = null;
        await _lab.SettleAsync();

        var scan = await _lab.ScanOfAsync(id);
        Assert.Equal((LibraryScanState.Failed, LibraryReasons.Interrupted), (scan.State, scan.Reason));
        Assert.Equal(LibraryScanState.Completed, (await _lab.ScanAsync(_folder)).State);
    }

    [Fact]
    public async Task A_folder_with_more_files_than_allowed_is_refused_as_a_whole()
    {
        for (var film = 1; film <= 10; film++)
        {
            _lab.Media.Video($"More/{film}.mkv");
        }

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Failed, LibraryReasons.TooManyFiles), (scan.State, scan.Reason));
        Assert.All(await _lab.FilesAsync(_folder), file => Assert.NotEqual(LibraryFileState.Missing, file.State));
    }

    [Fact]
    public async Task Never_more_than_two_files_are_read_at_once()
    {
        await _lab.ScanAsync(_folder);

        Assert.InRange(_lab.Probe.MostAtOnce, 1, 2);
    }

    [Fact]
    public async Task The_periodic_scan_covers_enabled_folders_once_per_interval()
    {
        await ScheduleAsync();
        var first = await LatestAsync(_folder);
        Assert.Equal((LibraryScanTrigger.Scheduled, LibraryScanState.Completed), (first!.Trigger, first.State));
        Assert.NotNull(await LatestAsync(await _lab.ManagedFolderAsync()));

        // The job asks every few minutes; the interval is what decides.
        await ScheduleAsync();
        Assert.Equal(first.Id, (await LatestAsync(_folder))!.Id);

        _lab.Clock.Advance(TimeSpan.FromDays(1.1));
        await ScheduleAsync();
        var second = await LatestAsync(_folder);
        Assert.NotEqual(first.Id, second!.Id);

        await _lab.WithAsync<LibraryRootService>(async roots =>
            Assert.True((await roots.UpdateAsync(_folder, name: null, enabled: false, autoAdopt: null)).IsSuccess));
        _lab.Clock.Advance(TimeSpan.FromDays(2));
        await ScheduleAsync();
        Assert.Equal(second.Id, (await LatestAsync(_folder))!.Id);
    }

    [Fact]
    public async Task A_periodic_scan_that_found_the_disk_missing_is_tried_again_soon_after_it_is_back()
    {
        var unplugged = _lab.PathOf("unplugged");
        Directory.Move(_lab.Media.Root, unplugged);
        await ScheduleAsync();
        Assert.Equal((LibraryScanState.Failed, LibraryReasons.RootUnavailable), Pair(await LatestAsync(_folder)));

        Directory.Move(unplugged, _lab.Media.Root);
        var failed = await LatestAsync(_folder);
        await ScheduleAsync();
        Assert.Equal(failed!.Id, (await LatestAsync(_folder))!.Id);

        _lab.Clock.Advance(LibraryScanService.FailedRetryAfter + TimeSpan.FromMinutes(1));
        await ScheduleAsync();
        var retried = await LatestAsync(_folder);
        Assert.NotEqual(failed.Id, retried!.Id);
        Assert.Equal((LibraryScanState.Completed, Films), (retried.State, retried.Seen));
    }

    [Fact]
    public async Task A_periodic_scan_does_not_overlap_one_that_is_running()
    {
        var id = await _lab.RequestScanAsync(_folder);

        await _lab.WithAsync<ICommandHandler<EnqueueLibraryScansCommand>>(async handler =>
            Assert.True((await handler.HandleAsync(new EnqueueLibraryScansCommand())).IsSuccess));

        Assert.Equal([id], (await ScansAsync(_folder)).Select(scan => scan.Id));
    }

    // -- helpers ----------------------------------------------------------------------------------

    private static string TitleOf(int film) => $"Film Number {(char)('A' + film - 1)}";

    private static string PathOf(int film) => $"{TitleOf(film)} ({1990 + film})/{TitleOf(film)} ({1990 + film}).mkv";

    private Task<Result> CancelAsync(Guid id) => _lab.WithAsync<LibraryScanService, Result>(scans => scans.CancelAsync(id));

    private async Task ScheduleAsync()
    {
        await _lab.WithAsync<ICommandHandler<EnqueueLibraryScansCommand>>(async handler =>
            Assert.True((await handler.HandleAsync(new EnqueueLibraryScansCommand())).IsSuccess));
        await _lab.SettleAsync();
    }

    private async Task<(LibraryScanState State, int Seen)> EndOfAsync(Guid id)
    {
        var scan = await _lab.ScanOfAsync(id);
        return (scan.State, scan.Seen);
    }

    private Task<IReadOnlyList<LibraryScan>> ScansAsync(Guid folder) =>
        _lab.WithAsync<LibraryFolderQuery, IReadOnlyList<LibraryScan>>(query => query.ListScansAsync(folder));

    private static (LibraryScanState State, string? Reason) Pair(LibraryScan? scan) => (scan!.State, scan.Reason);

    private async Task<LibraryScan?> LatestAsync(Guid folder) => (await ScansAsync(folder)).FirstOrDefault();
}
