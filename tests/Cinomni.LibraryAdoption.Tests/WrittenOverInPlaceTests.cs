using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A file in the library is another name of the one that was downloaded, so whoever writes over the first
/// writes over the second as well. That a download holds the same as the library proves nothing then, however
/// long its import goes on; only what was written down when the file landed does.
/// </summary>
public sealed class WrittenOverInPlaceTests : IAsyncLifetime
{
    private const string Pack = "Northern.Line.S01.1080p.BluRay.x264-GRP";
    private const string First = "Northern Line (2010)/Season 01/Northern Line - S01E01 - Part 1.mkv";
    private const string Second = "Northern Line (2010)/Season 01/Northern Line - S01E02 - Part 2.mkv";
    private const string Own = "the household's own copy";
    private const string Release = "Copper.Sky.2011.1080p.BluRay.x264-GRP";
    private const string Better = "Copper.Sky.2011.2160p.BluRay.x265-NEW";
    private const string Copper = $"{Release}/{Release}.mkv";

    private LibraryLab _lab = null!;
    private Guid _managed;
    private Guid _show;
    private Guid[] _episodes = [];

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_written_over");
        _lab.Films.Add("103", "Copper Sky", 2011);
        _lab.Shows.Add("201", "Northern Line", 2010, seasons: [2]);
        _managed = await _lab.ManagedFolderAsync();
        _show = await _lab.AddShowAsync("Northern Line", 2010, "201");
        _episodes = [.. (await _lab.EpisodesAsync(_show)).Select(episode => episode.Id)];
    }

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    public static TheoryData<string, bool> Moments()
    {
        var moments = new TheoryData<string, bool>();
        foreach (var moment in new[] { "while its import waits", "after two weeks of tries", "once its import has ended", "once its import was discarded" })
        {
            moments.Add(moment, false);
            moments.Add(moment, true);
        }

        return moments;
    }

    [Theory]
    [MemberData(nameof(Moments))]
    public async Task What_was_written_over_an_imported_file_does_not_go_with_its_title(string moment, bool isScanned)
    {
        await ImportHalfASeasonAsync();
        await ScanIfAsync(isScanned);
        WriteOver(First);
        await PassAsync(moment);
        await ScanIfAsync(isScanned);

        await _lab.RemoveWorkAsync(_show, deleteFiles: true);

        AssertIsTheHouseholds(First);
        // What the import did put there goes.
        Assert.False(File.Exists(_lab.Managed.PathOf(Second)));
    }

    [Theory]
    [MemberData(nameof(Moments))]
    public async Task What_was_written_over_an_imported_file_is_not_set_aside_for_an_upgrade(string moment, bool isScanned)
    {
        await ImportHalfASeasonAsync();
        await ScanIfAsync(isScanned);
        WriteOver(First);
        await PassAsync(moment);
        await ScanIfAsync(isScanned);

        await _lab.FinishEpisodesAsync(_show, [_episodes[0]], "Northern.Line.S01E01.2160p.BluRay.x265-NEW.mkv");

        AssertIsTheHouseholds(First);
        Assert.Empty(_lab.SetAside());
        var played = await _lab.PlayedForAsync(_episodes[0]);
        Assert.NotNull(played);
        Assert.NotEqual(First, played);
        await _lab.AssertCatalogueAgreesWithLibraryAsync();
    }

    [Fact]
    public async Task What_landed_is_still_what_the_import_says_after_it_tried_again()
    {
        await ImportHalfASeasonAsync();
        var landed = await MatchAsync("S01E01");
        WriteOver(First);

        await PassAsync("once its import has ended");

        var match = await MatchAsync("S01E01");
        Assert.Equal((ImportFileMatchState.Registered, landed.Hash, landed.Size), (match.State, match.Hash, match.Size));
    }

    [Fact]
    public async Task An_upgrade_that_landed_while_a_season_still_waits_is_an_import()
    {
        await ImportHalfASeasonAsync();
        _lab.Clock.Advance(TimeSpan.FromDays(1));
        await _lab.FinishEpisodesAsync(_show, [_episodes[0]], "Northern.Line.S01E01.2160p.BluRay.x265-NEW.mkv");
        Assert.Equal(First, await _lab.PlayedForAsync(_episodes[0]));
        Assert.Single(_lab.SetAside());

        // The season ends after it, and that does not make its older file the last one that landed there.
        await PassAsync("once its import has ended");
        await _lab.FinishEpisodesAsync(_show, [_episodes[0]], "Northern.Line.S01E01.2160p.REMUX.x265-TOP.mkv");
        Assert.Equal(First, await _lab.PlayedForAsync(_episodes[0]));
        Assert.Equal(2, _lab.SetAside().Count);

        await _lab.RemoveWorkAsync(_show, deleteFiles: true);
        Assert.False(File.Exists(_lab.Managed.PathOf(First)));
        Assert.False(File.Exists(_lab.Managed.PathOf(Second)));
    }

    // -- a download nobody imported ---------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_discarded_download_that_was_put_in_place_by_hand_is_the_households(bool isScanned, bool isUpgraded)
    {
        var copper = await _lab.AddFilmAsync("103", "Copper Sky", 2011);
        await _lab.FinishDownloadAsync(copper, $"{Release}.mkv");
        _lab.Probe.Fails = MediaProbeOutcome.Unavailable;
        await _lab.FinishDownloadAsync(copper, $"again/{Release}.mkv", height: 2160);
        _lab.Probe.Fails = null;
        await DiscardAsync(ImportJobState.Pending);

        _lab.Managed.Delete(Copper);
        File.Copy(Path.Combine(_lab.PathOf("staging"), "again", $"{Release}.mkv"), _lab.Managed.PathOf(Copper));
        var own = await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper));
        await ScanIfAsync(isScanned);
        if (isUpgraded)
        {
            await _lab.FinishDownloadAsync(copper, $"{Better}.mkv", height: 2160);
        }

        await _lab.RemoveWorkAsync(copper, deleteFiles: true);

        Assert.Equal(own, await File.ReadAllTextAsync(_lab.Managed.PathOf(Copper)));
        Assert.Empty(_lab.SetAside());
        Assert.False(File.Exists(_lab.Managed.PathOf($"{Better}/{Better}.mkv")));
    }

    // -- helpers ----------------------------------------------------------------------------------

    /// <summary>A season whose second episode cannot be analysed, so its import does not end.</summary>
    private async Task ImportHalfASeasonAsync()
    {
        _lab.Probe.Fails = MediaProbeOutcome.Unavailable;
        _lab.Probe.FailsOn = "S01E02";
        await _lab.FinishEpisodesAsync(_show, _episodes, Pack, "Northern.Line.S01E01.1080p.mkv", "Northern.Line.S01E02.1080p.mkv");
        Assert.True(File.Exists(_lab.Managed.PathOf(First)));
        Assert.False(File.Exists(_lab.Managed.PathOf(Second)));
        Assert.Equal(ImportJobState.Pending, (await JobAsync()).State);
        _lab.Clock.Advance(TimeSpan.FromMinutes(10));
    }

    /// <summary>What a plain copy over the file does: the name keeps its place on the disk, and so does the download's.</summary>
    private void WriteOver(string relativePath)
    {
        var before = File.ReadAllText(Path.Combine(_lab.PathOf("staging"), Pack, "Northern.Line.S01E01.1080p.mkv"));
        _lab.Managed.Video(relativePath, seconds: 5400, height: 2160, content: Own);
        Assert.NotEqual(before, File.ReadAllText(Path.Combine(_lab.PathOf("staging"), Pack, "Northern.Line.S01E01.1080p.mkv")));
    }

    private async Task PassAsync(string moment)
    {
        switch (moment)
        {
            case "while its import waits":
                return;
            case "after two weeks of tries":
                for (var day = 0; day < 14; day++)
                {
                    await TryAgainAsync();
                }

                Assert.Equal(ImportJobState.Pending, (await JobAsync()).State);
                return;
            case "once its import has ended":
                _lab.Probe.Fails = null;
                await TryAgainAsync();
                Assert.Equal(ImportJobState.Registered, (await JobAsync()).State);
                Assert.True(File.Exists(_lab.Managed.PathOf(Second)));
                return;
            case "once its import was discarded":
                await DiscardAsync(ImportJobState.Pending);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(moment), moment, null);
        }
    }

    private async Task TryAgainAsync()
    {
        _lab.Clock.Advance(TimeSpan.FromDays(1));
        await _lab.WithAsync<ImportRecovery>(recovery => recovery.RedriveDueAsync());
        await _lab.SettleAsync();
    }

    private async Task DiscardAsync(ImportJobState state)
    {
        var job = await _lab.WithAsync<ImportDbContext, ImportJob>(database => database.Jobs.AsNoTracking().SingleAsync(job => job.State == state));
        await _lab.WithAsync<ImportActions>(async actions =>
            Assert.True((await actions.RequestDiscardAsync(job.Id, deleteFiles: false, actorId: null)).IsSuccess));
        await _lab.SettleAsync();
        Assert.Equal(ImportJobState.Rejected, (await JobAsync(job.Id)).State);
    }

    private async Task ScanIfAsync(bool condition)
    {
        if (condition)
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(10));
            await _lab.ScanAsync(_managed);
        }
    }

    /// <summary>The import of the season, which is the first of the show.</summary>
    private Task<ImportJob> JobAsync(Guid? id = null) => _lab.WithAsync<ImportDbContext, ImportJob>(database =>
        database.Jobs.AsNoTracking().Include(job => job.Matches)
            .Where(job => id == null ? job.WorkId == _show : job.Id == id).OrderBy(job => job.CreatedAt).FirstAsync());

    private async Task<ImportFileMatch> MatchAsync(string episode) =>
        (await JobAsync()).Matches.Single(match => match.SourcePath.Contains(episode, StringComparison.Ordinal));

    private void AssertIsTheHouseholds(string relativePath)
    {
        Assert.True(File.Exists(_lab.Managed.PathOf(relativePath)), "The household's file is gone.");
        Assert.Contains(Own, File.ReadAllText(_lab.Managed.PathOf(relativePath)), StringComparison.Ordinal);
    }
}
