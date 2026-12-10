using System.Globalization;
using System.Text;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Downloads.Usenet;
using Cinomni.Kernel.Identifiers;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Cinomni.Downloads.Tests.FakeUsenetTools;
using static Cinomni.Downloads.Tests.YencWire;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// A packed Usenet release from its first article to the video Import takes: a hole the server left,
/// rebuilt from only the recovery data it takes; archives judged before they are opened; and every step
/// stopped part-way and run again. par2, lsar and unar are scripted; the database, the NNTP session and
/// the files on disk are real.
/// </summary>
[Collection(UsenetDownloadServiceTests.Ticks)]
public sealed class UsenetFinishingTests : IAsyncLifetime
{
    private static readonly byte[] Film = Encoding.ASCII.GetBytes("the film, whole, as the archive held it");

    private readonly DirectoryInfo _staging = Directory.CreateTempSubdirectory("cinomni-usenet-finish-");
    private readonly FakeNntpServer _server = new();
    private readonly FakeUsenetTools _tools = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_usenetfinish",
            new FakeTorrentEngine(),
            services =>
            {
                services.AddSingleton(new SidecarOptions { StagingPath = _staging.FullName.Replace('\\', '/') });
                services.AddSingleton(_server.Options);
                services.AddSingleton<IUsenetTools>(_tools);
            });

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _server.DisposeAsync();
        _staging.Delete(recursive: true);
    }

    [Fact]
    public async Task A_hole_is_rebuilt_from_only_the_recovery_it_needs_and_the_archive_is_unpacked_into_the_video()
    {
        var download = await ArrangeAsync(
            File("Film.part1.rar", "a1", "a2"),
            File("Film.part2.rar", "b1"),
            File("Film.par2", "p1"),
            File("Film.vol0+1.par2", "v1"),
            File("Film.vol1+2.par2", "v2"),
            File("Film.vol3+4.par2", "v3"),
            missing: ["a2"]);
        _tools.Verifications.Enqueue(_ => NeedsBlocks(2));
        _tools.Verifications.Enqueue(_ => Repairable());
        _tools.Repairs.Enqueue(_ => Repaired());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(Film, await System.IO.File.ReadAllBytesAsync(Path.Combine(download.Folder, "Film.mkv")));
        // The archives, the par2 data and every working file are gone: Import sees the video and the NZB.
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
        // Two blocks short: the one volume that holds exactly two was fetched, the other two never asked for.
        Assert.Contains(Id("v2"), _server.Requested);
        Assert.DoesNotContain(Id("v1"), _server.Requested);
        Assert.DoesNotContain(Id("v3"), _server.Requested);

        var steps = task.History.OrderBy(h => h.Seq).Select(h => (h.Trigger, h.Note)).ToList();
        Assert.Equal(
            ["Verify", "FetchRecovery", "Verify", "Repair", "Repaired", "Unpacked", "Completed"],
            steps.Select(s => s.Trigger).Where(t => t is not ("AddDownload" or "Downloading")));
        Assert.Equal("1 article was not on the server; par2 is to rebuild them.", steps.First(s => s.Trigger == "Verify").Note);
        Assert.Equal("par2 needs 2 more blocks; fetching 1 recovery file holding 2 recovery blocks.", steps.Single(s => s.Trigger == "FetchRecovery").Note);
        Assert.Equal("par2 rebuilt 2 blocks using 1 recovery file.", steps.Single(s => s.Trigger == "Repaired").Note);
        Assert.Equal($"Unpacked 1 video file ({Film.Length} bytes) from 1 archive.", steps.Single(s => s.Trigger == "Unpacked").Note);
        Assert.Equal(["Film.mkv"], task.Files.Select(f => f.Path));

        var completed = await OutboxAsync(DownloadEventNames.DownloadCompleted);
        Assert.Contains("Film.mkv", Assert.Single(completed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_release_short_of_more_blocks_than_it_carries_fails_with_both_numbers_and_fetches_no_recovery()
    {
        var download = await ArrangeAsync(
            File("Film.part1.rar", "a1", "a2"),
            File("Film.par2", "p1"),
            File("Film.vol0+1.par2", "v1"),
            File("Film.vol1+2.par2", "v2"),
            missing: ["a2"]);
        _tools.Verifications.Enqueue(_ => NeedsBlocks(40));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Error, task.State);
        Assert.Equal("40 blocks of this release are missing or damaged, and it carries 3 recovery blocks, so par2 cannot repair it.", task.LastError);
        Assert.DoesNotContain(Id("v1"), _server.Requested);
        Assert.DoesNotContain(Id("v2"), _server.Requested);
        Assert.Equal(["release.nzb"], EntriesOf(download));
        Assert.Single(await OutboxAsync(DownloadEventNames.DownloadFailed));
    }

    [Fact]
    public async Task A_release_that_needs_more_recovery_after_the_first_round_fetches_the_rest_and_then_gives_up()
    {
        var download = await ArrangeAsync(
            File("Film.part1.rar", "a1", "a2"),
            File("Film.par2", "p1"),
            File("Film.vol0+1.par2", "v1"),
            File("Film.vol1+2.par2", "v2"),
            missing: ["a2"]);
        _tools.Verifications.Enqueue(_ => NeedsBlocks(2));
        // The volume that should have covered it was itself damaged on the server.
        _tools.Verifications.Enqueue(_ => NeedsBlocks(1));
        _tools.Verifications.Enqueue(_ => NeedsBlocks(1));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Error, task.State);
        Assert.Contains(Id("v1"), _server.Requested);
        // Both numbers are what is left: par2's last need, and what the release still had to give.
        Assert.Equal("After 2 recovery files, par2 still needs 1 more block, and the release carries no more recovery data, so par2 cannot repair it.", task.LastError);
    }

    [Fact]
    public async Task Recovery_chosen_before_a_stop_is_fetched_rather_than_chosen_past()
    {
        var download = await ArrangeAsync(
            File("Film.part1.rar", "a1", "a2"),
            File("Film.par2", "p1"),
            File("Film.vol0+1.par2", "v1"),
            File("Film.vol1+2.par2", "v2"),
            missing: ["a2"]);
        await TickAsync();
        // As a stop leaves it: the choice written down, the row still verifying, nothing of it fetched.
        await System.IO.File.WriteAllTextAsync(Path.Combine(download.Folder, ".cinomni-usenet-recovery"), "damaged=2\nFilm.vol1+2.par2\n");
        _tools.Verifications.Enqueue(_ => NeedsBlocks(2));
        _tools.Verifications.Enqueue(_ => Repairable());
        _tools.Repairs.Enqueue(_ => Repaired());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Contains(Id("v2"), _server.Requested);
        Assert.DoesNotContain(Id("v1"), _server.Requested);
        Assert.Equal("par2 needs 2 more blocks; fetching the 1 recovery file already chosen.", task.History.Single(h => h.Trigger == "FetchRecovery").Note);
    }

    [Fact]
    public async Task A_missing_article_in_a_release_this_server_cannot_repair_fails_at_once()
    {
        _tools.Available = new UsenetToolAvailability(Par2: false, Unar: true, Lsar: true);
        var download = await ArrangeAsync(File("Film.part1.rar", "a1", "a2"), File("Film.par2", "p1"), missing: ["a2"]);

        var task = await SettleAsync(download);

        Assert.Equal(UsenetDownloadService.MissingWithoutParity, task.LastError);
        Assert.DoesNotContain(Id("p1"), _server.Requested);
    }

    [Fact]
    public async Task A_release_without_par2_is_unpacked_straight_away()
    {
        var download = await ArrangeAsync(File("Film.part1.rar", "a1"), File("Film.part2.rar", "b1"), File("Film.nfo", "n1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["list Film.part1.rar", "extract Film.part1.rar"], _tools.Calls);
        Assert.DoesNotContain(Id("n1"), _server.Requested);
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task An_archive_the_listing_refuses_is_never_extracted_and_leaves_only_the_nzb()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Ran(0, """{"lsarContents":[{"XADFileName":"Film.mkv","XADFileSize":10,"XADIsEncrypted":1}],"lsarProperties":{"XADIsEncrypted":1}}""");

        var task = await SettleAsync(download);

        Assert.Equal(ArchiveListing.Encrypted, task.LastError);
        Assert.DoesNotContain(_tools.Calls, call => call.StartsWith("extract", StringComparison.Ordinal));
        Assert.Equal(["release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task An_archive_lsar_cannot_read_is_refused()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Ran(2, """{"lsarFormatVersion":2,"lsarContents":[This archive requires a password to unpack.""");

        var task = await SettleAsync(download);

        Assert.Equal(ArchiveListing.Unreadable, task.LastError);
    }

    [Fact]
    public async Task An_extraction_that_writes_past_its_bound_is_stopped_and_refused()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", 10));
        _tools.Extractions.Enqueue((_, output, overLimit) =>
        {
            // The listing said ten bytes; the program writes far past the bound before anyone looks.
            using (var file = System.IO.File.Create(Path.Combine(output, "Film.mkv")))
            {
                file.SetLength(UnpackBound.Slack + (1L << 20));
            }

            return overLimit() ? new ToolRun(true, false, true, null, "", false, "") : Ran(0);
        });

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Error, task.State);
        Assert.StartsWith("The archive would unpack to", task.LastError, StringComparison.Ordinal);
        Assert.Equal(["release.nzb"], EntriesOf(download));
    }

    [SymbolicLinkFact]
    public async Task An_extraction_that_leaves_a_link_behind_is_refused_whatever_the_listing_said()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue((_, output, _) =>
        {
            System.IO.File.WriteAllBytes(Path.Combine(output, "Film.mkv"), Film);
            System.IO.File.CreateSymbolicLink(Path.Combine(output, "Other.mkv"), Path.GetTempPath());
            return Ran(0);
        });

        var task = await SettleAsync(download);

        Assert.Equal(ArchiveListing.HoldsLink, task.LastError);
        Assert.Equal(["release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task A_video_cut_into_numbered_pieces_is_joined_back_in_order()
    {
        var download = await ArrangeAsync(File("Film.mkv.002", "s2"), File("Film.mkv.001", "s1"));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(Content("s1").Concat(Content("s2")), await System.IO.File.ReadAllBytesAsync(Path.Combine(download.Folder, "Film.mkv")));
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task A_verification_stopped_part_way_runs_again_from_the_start()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"), File("Film.par2", "p1"));
        string? verified = null;
        _tools.Verifications.Enqueue(savePath =>
        {
            verified = System.IO.File.ReadAllText(Path.Combine(savePath, "Film.rar"));
            throw new OperationCanceledException("the host is stopping");
        });
        _tools.Verifications.Enqueue(_ => Intact());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();
        // What a stop in the middle of assembling leaves behind is built again from the parts, not trusted.
        await System.IO.File.WriteAllTextAsync(UsenetWorkspace.BuildingPath(download.Folder, "Film.rar"), "torn");

        await Assert.ThrowsAsync<OperationCanceledException>(FinishAsync);
        Assert.Equal(UsenetPhase.Verifying, (await GetTaskAsync(download)).UsenetPhase);
        Assert.Equal("<a1>", verified);

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["verify", "verify", "list Film.rar", "extract Film.rar"], _tools.Calls);
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task A_repair_stopped_part_way_runs_again()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"), File("Film.par2", "p1"));
        _tools.Verifications.Enqueue(_ => Repairable());
        _tools.Repairs.Enqueue(_ => throw new OperationCanceledException("the host is stopping"));
        _tools.Repairs.Enqueue(_ => Repaired());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();
        await FinishAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(FinishAsync);
        Assert.Equal(UsenetPhase.Repairing, (await GetTaskAsync(download)).UsenetPhase);

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(2, _tools.Calls.Count(call => call == "repair"));
        Assert.Equal("par2 repaired the release with the recovery data it carried.", task.History.Single(h => h.Trigger == "Repaired").Note);
    }

    [Fact]
    public async Task An_extraction_stopped_part_way_starts_again_in_a_clean_folder()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue((_, output, _) =>
        {
            System.IO.File.WriteAllText(Path.Combine(output, "Torn.mkv"), "half");
            throw new OperationCanceledException("the host is stopping");
        });
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(FinishAsync);
        Assert.Equal(UsenetPhase.Unpacking, (await GetTaskAsync(download)).UsenetPhase);

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["Film.mkv"], task.Files.Select(f => f.Path));
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task A_download_stopped_after_its_video_was_kept_finishes_without_unpacking_again()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        await TickAsync();
        Assert.Equal(UsenetPhase.Unpacking, (await GetTaskAsync(download)).UsenetPhase);

        // As a stop leaves it: the video moved out and recorded, the archive already removed, the row not yet updated.
        await System.IO.File.WriteAllBytesAsync(Path.Combine(download.Folder, "Film.mkv"), Film);
        await System.IO.File.WriteAllTextAsync(Path.Combine(download.Folder, ".cinomni-usenet-unpacked"), "Film.mkv\n");
        System.IO.File.Delete(Path.Combine(download.Folder, "Film.rar"));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Empty(_tools.Calls);
        Assert.Equal(["Film.mkv", "release.nzb"], EntriesOf(download));
    }

    [Fact]
    public async Task A_download_removed_while_it_was_being_finished_keeps_its_removal()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue((archive, output, overLimit) =>
        {
            // The operator removes the download while the program runs.
            using (var scope = _provider.CreateAsyncScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<DownloadsDbContext>();
                var task = dbContext.Tasks.Include(t => t.History).Single(t => t.AttemptId == download.AttemptId);
                var before = task.History.Count;
                task.Remove(DateTimeOffset.UtcNow);
                dbContext.History.AddRange(task.History.Skip(before));
                dbContext.SaveChanges();
            }

            return Writes("Film.mkv", Film)(archive, output, overLimit);
        });
        await TickAsync();

        await FinishAsync();

        Assert.Equal(DownloadState.Removed, (await GetTaskAsync(download)).State);
        Assert.Empty(await OutboxAsync(DownloadEventNames.DownloadCompleted));
    }

    [Fact]
    public async Task A_repair_runs_in_a_folder_that_holds_only_the_release_and_cannot_touch_the_nzb()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"), File("Film.par2", "p1"));
        var nzb = await System.IO.File.ReadAllTextAsync(Path.Combine(download.Folder, "release.nzb"));
        _tools.Verifications.Enqueue(_ => Repairable());
        _tools.Repairs.Enqueue(room =>
        {
            // A set that names files the module keeps: par2 would write them where it runs.
            System.IO.File.WriteAllText(Path.Combine(room, "release.nzb"), "rewritten");
            System.IO.File.WriteAllText(Path.Combine(room, ".cinomni-usenet-unpacked"), "../../../etc/passwd\n");
            return Repaired();
        });
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();
        await FinishAsync();
        await FinishAsync();

        Assert.Equal(Path.GetFullPath(Path.Combine(download.Folder, ".cinomni-repair")), Path.GetFullPath(_tools.RepairedIn!));
        Assert.Equal(["Film.par2", "Film.rar"], _tools.RepairFolderHeld);
        Assert.Equal(nzb, await System.IO.File.ReadAllTextAsync(Path.Combine(download.Folder, "release.nzb")));
        Assert.False(Directory.Exists(Path.Combine(download.Folder, ".cinomni-repair")));
        Assert.False(System.IO.File.Exists(Path.Combine(download.Folder, ".cinomni-usenet-unpacked")));

        var task = await SettleAsync(download);
        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["Film.mkv"], task.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task A_recovery_set_naming_a_file_of_the_module_is_never_repaired()
    {
        var download = await ArrangeAsync(
            File("Film.rar", "a1"),
            File("Film.par2", "p1"),
            bodies: new Dictionary<string, byte[]> { ["p1"] = DescriptionPacket(".cinomni-usenet-unpacked") });
        _tools.Verifications.Enqueue(_ => Repairable());

        var task = await SettleAsync(download);

        Assert.Equal(UsenetPostProcessor.ParityEscapes, task.LastError);
        Assert.DoesNotContain("repair", _tools.Calls);
    }

    [Fact]
    public async Task A_repair_stopped_with_the_release_in_its_folder_puts_the_files_back_first()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"), File("Film.par2", "p1"));
        _tools.Verifications.Enqueue(_ => Repairable());
        _tools.Repairs.Enqueue(_ => Repaired());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();
        await FinishAsync();
        // As a crash in the middle of a repair leaves it: the release moved into the repair folder.
        var room = Directory.CreateDirectory(Path.Combine(download.Folder, ".cinomni-repair")).FullName;
        System.IO.File.Move(Path.Combine(download.Folder, "Film.rar"), Path.Combine(room, "Film.rar"));
        System.IO.File.Move(Path.Combine(download.Folder, "Film.par2"), Path.Combine(room, "Film.par2"));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["Film.par2", "Film.rar"], _tools.RepairFolderHeld);
    }

    [Fact]
    public async Task A_record_of_kept_videos_that_reaches_outside_is_not_trusted()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        await TickAsync();
        await System.IO.File.WriteAllTextAsync(Path.Combine(download.Folder, ".cinomni-usenet-unpacked"), "../../../etc/passwd\n");

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(["Film.mkv"], task.Files.Select(f => f.Path));
        Assert.DoesNotContain("passwd", Assert.Single(await OutboxAsync(DownloadEventNames.DownloadCompleted)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hole_par2_cannot_be_asked_about_fails_the_download_instead_of_completing_it()
    {
        var download = await ArrangeAsync(File("Film.mkv", "m1", "m2"), File("Film.par2", "p1"), missing: ["m2"]);
        await TickAsync();
        Assert.Equal(UsenetPhase.Verifying, (await GetTaskAsync(download)).UsenetPhase);
        // par2 was there when the articles were fetched and is not now.
        _tools.Available = new UsenetToolAvailability(Par2: false, Unar: true, Lsar: true);

        var task = await SettleAsync(download);

        Assert.Equal(UsenetPostProcessor.HolesWithoutPar2, task.LastError);
        Assert.Empty(_tools.Calls);
    }

    [Fact]
    public async Task A_hole_in_a_file_the_par2_set_does_not_describe_fails_even_when_par2_finds_its_own_files_whole()
    {
        var download = await ArrangeAsync(File("Film.part1.rar", "a1", "a2"), File("Film.part2.rar", "b1"), File("Film.par2", "p1"), missing: ["a2"]);
        _tools.Verifications.Enqueue(_ => Ran(0, "Loading \"Film.par2\".\nTarget: \"Film.part2.rar\" - found.\n\nAll files are correct, repair is not required.\n"));

        var task = await SettleAsync(download);

        Assert.Equal(UsenetPostProcessor.HolesOutsideParity, task.LastError);
    }

    [Fact]
    public async Task Removing_a_download_stops_its_running_step_and_deletes_its_files_afterwards()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"));
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.RunUntilStopped = true;
        await TickAsync();
        var finishing = FinishAsync();
        await _tools.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        bool removed;
        await using (var scope = _provider.CreateAsyncScope())
        {
            var taskId = (await GetTaskAsync(download)).Id;
            removed = await scope.ServiceProvider.GetRequiredService<DownloadService>()
                .RemoveAsync(new DownloadTaskId(taskId), deleteFiles: true);
        }

        await finishing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(removed);
        Assert.Equal(DownloadState.Removed, (await GetTaskAsync(download)).State);
        Assert.False(Directory.Exists(download.Folder));
        Assert.Single(await OutboxAsync(DownloadEventNames.DownloadFailed));
        Assert.Empty(await OutboxAsync(DownloadEventNames.DownloadCompleted));
    }

    [Fact]
    public async Task Pausing_a_download_stops_its_running_repair_and_resuming_it_runs_the_repair_again()
    {
        var download = await ArrangeAsync(File("Film.rar", "a1"), File("Film.par2", "p1"));
        _tools.Verifications.Enqueue(_ => Repairable());
        await TickAsync();
        await FinishAsync();
        _tools.RunUntilStopped = true;
        var finishing = FinishAsync();
        await _tools.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var taskId = new DownloadTaskId((await GetTaskAsync(download)).Id);

        await using (var scope = _provider.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<DownloadService>().PauseAsync(taskId));
        }

        await finishing.WaitAsync(TimeSpan.FromSeconds(30));
        var paused = await GetTaskAsync(download);
        Assert.Equal(DownloadState.Paused, paused.State);
        Assert.Equal(UsenetPhase.Repairing, paused.UsenetPhase);
        // The release came back out of the repair folder when the step stopped.
        Assert.True(System.IO.File.Exists(Path.Combine(download.Folder, "Film.rar")));
        Assert.False(Directory.Exists(Path.Combine(download.Folder, ".cinomni-repair")));
        // Paused, nothing picks it up.
        await FinishAsync();
        Assert.Equal(1, _tools.Calls.Count(call => call == "repair"));

        await using (var scope = _provider.CreateAsyncScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<DownloadService>().ResumeAsync(taskId));
        }

        _tools.Repairs.Enqueue(_ => Repaired());
        _tools.List = _ => Listing(("Film.mkv", Film.Length));
        _tools.Extractions.Enqueue(Writes("Film.mkv", Film));
        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(2, _tools.Calls.Count(call => call == "repair"));
    }

    [Fact]
    public async Task A_video_cut_into_pieces_numbered_from_zero_is_joined()
    {
        var download = await ArrangeAsync(File("Film.mkv.000", "s0"), File("Film.mkv.001", "s1"));

        var task = await SettleAsync(download);

        Assert.Equal(DownloadState.Completed, task.State);
        Assert.Equal(Content("s0").Concat(Content("s1")), await System.IO.File.ReadAllBytesAsync(Path.Combine(download.Folder, "Film.mkv")));
    }

    /// <summary>A par2 file description packet naming <paramref name="name"/>, as the PAR 2.0 layout has it.</summary>
    private static byte[] DescriptionPacket(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        var packet = new byte[64 + 56 + ((bytes.Length + 3) / 4 * 4)];
        "PAR2\0PKT"u8.CopyTo(packet);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
        "PAR 2.0\0FileDesc"u8.CopyTo(packet.AsSpan(48));
        bytes.CopyTo(packet.AsSpan(120));
        return packet;
    }

    private sealed record Arranged(Guid AttemptId, string Folder);

    private sealed record NzbEntry(string Name, string[] Segments);

    private static NzbEntry File(string name, params string[] segments) => new(name, segments);

    private static string Id(string segment) => $"{segment}@example";

    /// <summary>Each segment's bytes are its own name, so what was joined can be told apart.</summary>
    private static byte[] Content(string segment) => Encoding.ASCII.GetBytes($"<{segment}>");

    private async Task<Arranged> ArrangeAsync(
        NzbEntry first,
        NzbEntry? second = null,
        NzbEntry? third = null,
        NzbEntry? fourth = null,
        NzbEntry? fifth = null,
        NzbEntry? sixth = null,
        string[]? missing = null,
        Dictionary<string, byte[]>? bodies = null)
    {
        var entries = new[] { first, second, third, fourth, fifth, sixth }.Where(entry => entry is not null).Cast<NzbEntry>().ToList();
        var nzb = new StringBuilder("<nzb>");
        foreach (var entry in entries)
        {
            nzb.Append(CultureInfo.InvariantCulture, $"<file subject=\"&quot;{entry.Name}&quot; yEnc (1/{entry.Segments.Length})\"><segments>");
            for (var i = 0; i < entry.Segments.Length; i++)
            {
                var segment = entry.Segments[i];
                var body = bodies is not null && bodies.TryGetValue(segment, out var given) ? given : Content(segment);
                nzb.Append(CultureInfo.InvariantCulture, $"<segment bytes=\"{body.Length}\" number=\"{i + 1}\">{Id(segment)}</segment>");
                if (missing is null || !missing.Contains(segment))
                {
                    _server.Add(Id(segment), SignedArticle(body));
                }
            }

            nzb.Append("</segments></file>");
        }

        var attemptId = Uuid7.New();
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().AddDownloadAsync(
                attemptId: attemptId,
                intentId: Uuid7.New(),
                workId: Uuid7.New(),
                targetId: Uuid7.New(),
                releaseGuid: "n1",
                downloadUrl: "https://indexer.example/nzb/n1",
                protocol: DownloadProtocols.Usenet);
        }

        var folder = Path.Combine(_staging.FullName, attemptId.ToString());
        Directory.CreateDirectory(folder);
        await System.IO.File.WriteAllTextAsync(Path.Combine(folder, "release.nzb"), nzb.Append("</nzb>").ToString());
        return new Arranged(attemptId, folder);
    }

    /// <summary>Ticks and finishing steps, alternately, as the scheduled job and the worker would, until the download settles.</summary>
    private async Task<DownloadTask> SettleAsync(Arranged download)
    {
        for (var step = 0; step < 30; step++)
        {
            var task = await GetTaskAsync(download);
            if (task.State is DownloadState.Completed or DownloadState.Error or DownloadState.Removed)
            {
                return task;
            }

            await TickAsync();
            await FinishAsync();
        }

        throw new InvalidOperationException("The download did not settle.");
    }

    private async Task TickAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UsenetDownloadService>().AdvanceAsync(CancellationToken.None);
    }

    private async Task FinishAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<UsenetPostProcessor>().ProcessNextAsync(CancellationToken.None);
    }

    private static string[] EntriesOf(Arranged download) =>
        [.. Directory.GetFileSystemEntries(download.Folder).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal)];

    private async Task<DownloadTask> GetTaskAsync(Arranged download)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .Include(t => t.Files)
            .SingleAsync(t => t.AttemptId == download.AttemptId);
    }

    private async Task<List<string>> OutboxAsync(string eventType)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Outbox
            .Where(message => message.EventType == eventType)
            .Select(message => message.Payload)
            .ToListAsync();
    }
}
