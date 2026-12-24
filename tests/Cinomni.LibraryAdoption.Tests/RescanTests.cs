using Cinomni.Catalog.Contracts;
using Cinomni.Catalog.Messaging;
using Cinomni.Kernel.Messaging;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Results;
using Cinomni.Library.Contracts;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// What later scans do: nothing about a file that has not changed, and as little as possible to one that
/// has. The identity of a file, and with it the asset that people's progress hangs on, survives a change of
/// content, a rename and an absence.
/// </summary>
public sealed class RescanTests : IAsyncLifetime
{
    private const string Harbour = "The Quiet Harbour (1998)/The Quiet Harbour (1998).mkv";
    private const string Copper = "Copper Sky (2011)/Copper Sky (2011).mkv";

    private LibraryLab _lab = null!;
    private Guid _folder;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_rescan");
        _lab.Films.Add("101", "The Quiet Harbour", 1998);
        _lab.Films.Add("102", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [30]);
        _lab.Media.Video(Harbour);
        _lab.Media.Video(Copper);
        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task A_second_scan_of_an_unchanged_folder_reads_nothing_asks_nothing_and_writes_nothing()
    {
        // One of each: in the library, extra copies of two kinds, waiting for a person, left out, and an
        // episode whose series is not adopted.
        _lab.Media.Video("Copper Sky (2011)/Copper Sky (2011) - copy.mkv", content: Copper);
        _lab.Media.Video("Copper Sky (2011)/Copper Sky (2011) 720p.mkv", height: 720);
        _lab.Media.Video("Unheard Of (2003).mkv");
        _lab.Media.Video("The Quiet Harbour (1998)/holiday.mkv");
        _lab.Media.Video("Northern Line/Season 01/Northern Line S01E01.mkv");
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        await _lab.ActAsync((actions, ids) => actions.IgnoreAsync(ids), "Unheard Of (2003).mkv");
        // The first scan after adopting settles what the adoption changed for the others.
        await _lab.ScanAsync(_folder);
        var before = await _lab.FilesAsync(_folder);
        _lab.Probe.Forget();
        _lab.Films.Forget();
        _lab.Shows.Forget();

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, 7, 7), (scan.State, scan.Seen, scan.Unchanged));
        Assert.Equal((0, 0, 0, 0), (scan.New, scan.Changed, scan.Moved, scan.Missing));
        Assert.Empty(_lab.Probe.Asked);
        Assert.Equal(0, _lab.Films.Questions + _lab.Shows.Questions);
        // The version is bumped by every write to a row, and compares every column with it.
        Assert.Equal(before.Select(Summary), (await _lab.FilesAsync(_folder)).Select(Summary));
    }

    [Fact]
    public async Task A_file_with_new_content_is_read_again_and_stays_the_same_asset()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Harbour);
        _lab.Probe.Forget();

        _lab.Media.Video(Harbour, seconds: 7200, height: 2160, content: "a better copy");
        File.SetLastWriteTimeUtc(_lab.Media.PathOf(Harbour), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((1, 1), (scan.Changed, scan.Unchanged));
        Assert.Equal([_lab.Media.PathOf(Harbour)], _lab.Probe.Asked);
        var file = await _lab.FileAsync(Harbour);
        Assert.Equal((LibraryFileState.Registered, before.AssetId, before.WorkId), (file.State, file.AssetId, file.WorkId));
        var asset = await _lab.AssetAsync(file.AssetId);
        Assert.Equal(MediaAssetState.Active, asset.State);
        Assert.Equal(2160, asset.CurrentVersion!.Streams.Single(stream => stream.Type == MediaStreamType.Video).Height);
    }

    [Fact]
    public async Task A_new_date_on_the_same_content_is_noted_and_changes_nothing_else()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Harbour);
        _lab.Probe.Forget();

        File.SetLastWriteTimeUtc(_lab.Media.PathOf(Harbour), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await _lab.ScanAsync(_folder);

        Assert.Empty(_lab.Probe.Asked);
        var file = await _lab.FileAsync(Harbour);
        Assert.Equal((before.AssetId, before.AssetRevision), (file.AssetId, file.AssetRevision));
        Assert.Equal(2, (await _lab.ScanAsync(_folder)).Unchanged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_somebody_renamed_or_moved_keeps_its_identity(bool acrossDisks)
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Harbour);
        _lab.Films.Forget();
        const string Elsewhere = "Drama/Quiet Harbour, The [1998].mkv";

        if (acrossDisks)
        {
            // A move between disks is a copy and a deletion: another inode, and only the content is the same.
            _lab.Media.Video(Elsewhere, content: Harbour);
            _lab.Media.Write("unrelated.txt", "keeps the old inode number from being used again at once");
            _lab.Media.Delete(Harbour);
        }
        else
        {
            _lab.Media.Move(Harbour, Elsewhere);
        }

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((1, 0, 0), (scan.Moved, scan.New, scan.Missing));
        var file = await _lab.FileAsync(Elsewhere);
        Assert.Equal((before.Id, before.AssetId, LibraryFileState.Registered), (file.Id, file.AssetId, file.State));
        Assert.Equal(2, (await _lab.FilesAsync(_folder)).Count);
        var asset = await _lab.AssetAsync(before.AssetId);
        Assert.Equal((MediaAssetState.Active, _lab.Media.PathOf(Elsewhere)), (asset.State, asset.CurrentVersion!.FullPath));
        Assert.Empty(_lab.Films.Searches);
    }

    [Fact]
    public async Task A_file_that_is_gone_is_missing_and_not_wanted_and_comes_back_by_itself()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var before = await _lab.FileAsync(Harbour);
        // The administrator asked Cinomni to keep looking after this title. That it goes missing from the
        // disk is still not a reason to download it.
        await _lab.MonitorAsync(before.WorkId!.Value);
        File.Move(_lab.Media.PathOf(Harbour), _lab.PathOf("elsewhere"));

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, 1, 0), (scan.State, scan.Missing, scan.MissingUnconfirmed));
        var file = await _lab.FileAsync(Harbour);
        Assert.Equal((LibraryFileState.Missing, LibraryReasons.FileGone), (file.State, file.Reason));
        Assert.NotNull(file.MissingSince);
        Assert.Equal(MediaAssetState.Missing, (await _lab.AssetAsync(before.AssetId)).State);
        Assert.Equal((false, 0), await AvailabilityOfAsync("The Quiet Harbour"));
        await _lab.SweepAsync();
        await _lab.AssertNothingWasAcquiredAsync(goals: 1);

        // Scanning again neither counts it as newly missing nor writes about it.
        Assert.Equal(0, (await _lab.ScanAsync(_folder)).Missing);
        Assert.Equal(file.Version, (await _lab.FileAsync(Harbour)).Version);

        File.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf(Harbour));
        await _lab.ScanAsync(_folder);

        file = await _lab.FileAsync(Harbour);
        Assert.Equal((LibraryFileState.Registered, before.AssetId, null), (file.State, file.AssetId, file.MissingSince));
        Assert.Equal(MediaAssetState.Active, (await _lab.AssetAsync(before.AssetId)).State);
        Assert.Equal((true, 0), await AvailabilityOfAsync("The Quiet Harbour"));
        await _lab.AssertNothingBrokeAsync();
    }

    [Fact]
    public async Task The_catalogue_says_a_file_is_missing_until_it_is_back_or_its_folder_is_forgotten()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        Assert.Equal(0, await MissingFilesOfAsync("The Quiet Harbour"));
        File.Move(_lab.Media.PathOf(Harbour), _lab.PathOf("elsewhere"));

        await _lab.ScanAsync(_folder);
        Assert.Equal(1, await MissingFilesOfAsync("The Quiet Harbour"));
        Assert.Equal(0, await MissingFilesOfAsync("Copper Sky"));

        File.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf(Harbour));
        await _lab.ScanAsync(_folder);
        Assert.Equal((true, 0), await AvailabilityOfAsync("The Quiet Harbour"));
        Assert.Equal(0, await MissingFilesOfAsync("The Quiet Harbour"));

        // Gone again, and this time the folder is taken out of the library: nobody waits for the file any more.
        File.Move(_lab.Media.PathOf(Harbour), _lab.PathOf("elsewhere"));
        await _lab.ScanAsync(_folder);
        Assert.Equal(1, await MissingFilesOfAsync("The Quiet Harbour"));
        await _lab.WithAsync<LibraryRootService>(async roots => Assert.True((await roots.RemoveAsync(_folder)).IsSuccess));
        await _lab.SettleAsync();
        Assert.Equal((false, 0), await AvailabilityOfAsync("The Quiet Harbour"));
        Assert.Equal(0, await MissingFilesOfAsync("The Quiet Harbour"));
        await _lab.AssertNothingWasAcquiredAsync();
    }

    [Fact]
    public async Task A_late_command_saying_a_file_is_gone_does_not_undo_its_return()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        var file = await _lab.FileAsync(Harbour);
        File.Move(_lab.Media.PathOf(Harbour), _lab.PathOf("elsewhere"));
        await _lab.ScanAsync(_folder);
        File.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf(Harbour));
        await _lab.ScanAsync(_folder);
        Assert.Equal((true, 0), await AvailabilityOfAsync("The Quiet Harbour"));

        // The command of the first scan is run again, or only now, after the file is playing once more.
        var late = new MarkUnitsUnavailableCommand(file.WorkId!.Value, [file.WorkId.Value]);
        await _lab.WithAsync<ICommandHandler<MarkUnitsUnavailableCommand>>(async handler =>
            Assert.True((await handler.HandleAsync(late)).IsSuccess));

        Assert.Equal((true, 0), await AvailabilityOfAsync("The Quiet Harbour"));
    }

    [Fact]
    public async Task A_folder_that_is_not_there_proves_nothing_about_its_files()
    {
        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        foreach (var work in await _lab.WorksAsync())
        {
            await _lab.MonitorAsync(work.Id);
        }

        Directory.Move(_lab.Media.Root, _lab.PathOf("unplugged"));

        await AssertUnavailableAsync();

        // The disk is not mounted, and its mount point is an empty folder.
        Directory.CreateDirectory(_lab.Media.Root);
        await AssertUnavailableAsync();

        Directory.Delete(_lab.Media.Root);
        Directory.Move(_lab.PathOf("unplugged"), _lab.Media.Root);
        Assert.Equal((LibraryScanState.Completed, 2), await StateAndUnchangedAsync());

        async Task AssertUnavailableAsync()
        {
            var scan = await _lab.ScanAsync(_folder);
            Assert.Equal((LibraryScanState.Failed, LibraryReasons.RootUnavailable), (scan.State, scan.Reason));
            Assert.All(await _lab.FilesAsync(_folder), file => Assert.Equal(LibraryFileState.Registered, file.State));
            Assert.All(await _lab.AssetsAsync(), asset => Assert.Equal(MediaAssetState.Active, asset.State));

            // The titles stay in the library as they were, and looking for what is wanted finds nothing to get:
            // the two goals are the ones that following the titles opened.
            Assert.Equal(((true, 0), 0), (await AvailabilityOfAsync("Copper Sky"), await MissingFilesOfAsync("Copper Sky")));
            await _lab.SweepAsync();
            await _lab.AssertNothingWasAcquiredAsync(goals: 2);
        }

        async Task<(LibraryScanState State, int Unchanged)> StateAndUnchangedAsync()
        {
            var scan = await _lab.ScanAsync(_folder);
            return (scan.State, scan.Unchanged);
        }
    }

    [Fact]
    public async Task Many_files_gone_at_once_are_only_missing_when_a_person_says_so()
    {
        for (var episode = 1; episode <= 30; episode++)
        {
            _lab.Media.Video($"Northern Line/Season 01/Northern Line S01E{episode:00}.mkv");
        }

        await _lab.ScanAsync(_folder);
        await _lab.AdoptEverythingAsync(_folder);
        Directory.Move(_lab.Media.PathOf("Northern Line"), _lab.PathOf("elsewhere"));

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, LibraryReasons.MissingNeedsConfirmation), (scan.State, scan.Reason));
        Assert.Equal((0, 30), (scan.Missing, scan.MissingUnconfirmed));
        Assert.All(await _lab.FilesAsync(_folder), file => Assert.Equal(LibraryFileState.Registered, file.State));

        // A scheduled scan asks again; it does not wear the question down.
        Assert.Equal(30, (await _lab.ScanAsync(_folder)).MissingUnconfirmed);

        var latest = await _lab.WithAsync<LibraryFolderQuery, LibraryScan>(async query => (await query.ListScansAsync(_folder))[0]);
        var confirmed = await _lab.WithAsync<LibraryScanService, Result<LibraryScan>>(
            scans => scans.ConfirmMissingAsync(latest.Id, requestedBy: null));
        Assert.True(confirmed.IsSuccess);
        await _lab.SettleAsync();

        var ended = await _lab.ScanOfAsync(confirmed.Value.Id);
        Assert.Equal((LibraryScanState.Completed, 30, 0), (ended.State, ended.Missing, ended.MissingUnconfirmed));
        Assert.Equal(30, (await _lab.AssetsAsync()).Count(asset => asset.State == MediaAssetState.Missing));
        Assert.Equal((false, 0), await AvailabilityOfAsync("Northern Line"));
        Assert.Equal(30, await MissingFilesOfAsync("Northern Line"));

        Directory.Move(_lab.PathOf("elsewhere"), _lab.Media.PathOf("Northern Line"));
        await _lab.ScanAsync(_folder);
        Assert.Equal((true, 30), await AvailabilityOfAsync("Northern Line"));
        Assert.Equal(32, (await _lab.AssetsAsync()).Count(asset => asset.State == MediaAssetState.Active));
    }

    /// <summary>Whether the catalogue offers a title, and how many episodes of it can be played.</summary>
    private async Task<(bool IsAvailable, int Episodes)> AvailabilityOfAsync(string title)
    {
        var work = (await _lab.WorksAsync()).Single(candidate => candidate.Title == title);
        var summary = await _lab.WithAsync<ICatalogQuery, WorkSummary?>(catalog => catalog.GetByIdAsync(new WorkId(work.Id)));
        return (summary!.HasAsset, summary.AvailableEpisodeCount);
    }

    private async Task<int> MissingFilesOfAsync(string title)
    {
        var work = (await _lab.WorksAsync()).Single(candidate => candidate.Title == title);
        var summary = await _lab.WithAsync<ICatalogQuery, WorkSummary?>(catalog => catalog.GetByIdAsync(new WorkId(work.Id)));
        return summary!.MissingFileCount;
    }

    private static string Summary(LibraryFile file) =>
        $"{file.RelativePath} {file.State} {file.Reason} {file.Version} {file.AssetId} {file.AssetRevision} {file.LastSeenAt:O}";
}
