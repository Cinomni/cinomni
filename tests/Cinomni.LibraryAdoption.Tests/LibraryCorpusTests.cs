using System.Diagnostics;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Library.Contracts;
using Xunit.Abstractions;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// L1 of the test matrix: a thousand files whose identity is known beforehand, through an interrupted scan,
/// an interrupted adoption and a second scan. Each file has to end up as what it is, whatever cannot be
/// told apart has to wait for a person, and the folder has to be byte for byte what it was.
/// </summary>
public sealed class LibraryCorpusTests(ITestOutputHelper output) : IAsyncLifetime
{
    private LibraryLab _lab = null!;

    public async Task InitializeAsync() => _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_corpus");

    public async Task DisposeAsync() => await _lab.DisposeAsync();

    [Fact]
    public async Task A_thousand_files_are_adopted_as_what_they_are_through_two_interruptions()
    {
        var clock = Stopwatch.StartNew();
        var corpus = Corpus.Create(_lab.Media, _lab.Films, _lab.Shows);
        Assert.Equal(1000, corpus.Count);
        Assert.Equal(1000, corpus.Select(file => file.Path).Distinct().Count());
        var untouched = _lab.Media.Inventory();
        var folder = await _lab.AddFolderAsync();
        Report("The folder was made");

        // Stopped halfway, the way a power cut does it: in the middle of a batch.
        var id = await _lab.RequestScanAsync(folder);
        using var stop = new CancellationTokenSource();
        _lab.Probe.OnProbe = _ =>
        {
            if (_lab.Probe.Asked.Count >= 510)
            {
                stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _lab.ScanStepAsync(stop.Token));
        var halfway = await _lab.ScanOfAsync(id);
        Assert.Equal((LibraryScanState.Running, 500), (halfway.State, halfway.Seen));
        Report("Half of it was scanned");

        _lab.Probe.OnProbe = null;
        await _lab.RestartAsync();
        await _lab.SettleAsync();
        Report("The scan was resumed and finished");

        var scan = await _lab.ScanOfAsync(id);
        Assert.Equal((LibraryScanState.Completed, null), (scan.State, scan.Reason));
        Assert.Equal((1000, 1000, 0, 0), (scan.Seen, scan.New, scan.Failed, scan.Missing));
        Assert.Equal((940, 40, 20), (scan.Matched, scan.Duplicates, scan.NeedsReview));
        // What was saved before the interruption was not read again: only the batch that was lost was.
        Assert.InRange(_lab.Probe.Asked.Count, 1000, 1000 + new Import.Application.LibraryFolders.LibraryFolderOptions().BatchSize);
        AssertBelieved(corpus, await _lab.FilesAsync(folder), LibraryFileState.Matched);
        Assert.Empty(await _lab.WorksAsync());

        // One question per title and not per file. Only what the interruption lost is asked again.
        Assert.InRange(_lab.Films.Questions + _lab.Shows.Questions, Corpus.Films, Corpus.Films + 110);

        // Adoption is cut off too.
        Assert.Equal(940, await AcceptAsync(folder));
        for (var step = 0; step < 6; step++)
        {
            Assert.True(await _lab.AdoptStepAsync());
        }

        await _lab.RestartAsync();
        await _lab.SettleAsync();
        Report("It was adopted");

        var files = await _lab.FilesAsync(folder);
        AssertBelieved(corpus, files, LibraryFileState.Registered);
        await AssertRegisteredOnceAsync(corpus, files);
        await _lab.AssertNothingWasAcquiredAsync();

        _lab.Probe.Forget();
        var questions = _lab.Films.Questions + _lab.Shows.Questions;
        scan = await _lab.ScanAsync(folder);
        Report("It was scanned again");

        Assert.Equal((LibraryScanState.Completed, 1000, 1000), (scan.State, scan.Seen, scan.Unchanged));
        Assert.Empty(_lab.Probe.Asked);
        Assert.Equal(questions, _lab.Films.Questions + _lab.Shows.Questions);
        Assert.Equal(files.Select(file => (file.Id, file.Version)), (await _lab.FilesAsync(folder)).Select(file => (file.Id, file.Version)));
        Assert.Equal(untouched, _lab.Media.Inventory());
        Report("Everything was compared");

        void Report(string what) => output.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} s  {what}.");
    }

    private async Task<int> AcceptAsync(Guid folder)
    {
        var adopted = await _lab.WithAsync<Import.Application.LibraryFolders.LibraryFileActions, Kernel.Results.Result<Import.Application.LibraryFolders.LibraryActionResult>>(
            actions => actions.AdoptMatchedAsync(folder));
        return adopted.Value.Accepted;
    }

    /// <summary>Every file against what it is, all at once, so that a failure shows all that is wrong.</summary>
    private static void AssertBelieved(IReadOnlyList<CorpusFile> corpus, List<LibraryFile> files, LibraryFileState accepted)
    {
        var known = files.ToDictionary(file => file.RelativePath);
        var wrong = new List<string>();
        foreach (var expected in corpus)
        {
            var state = expected.Copy is not null ? LibraryFileState.Duplicate
                : expected.Reason is not null ? LibraryFileState.NeedsReview
                : accepted;
            var should = $"{state} {expected.Title} {expected.Copy} {expected.Reason}";
            var file = known.GetValueOrDefault(expected.Path);
            var isAmbiguous = expected.Reason is not null;
            var actual = file is null
                ? "unknown"
                : $"{file.State} {(isAmbiguous ? null : file.MatchExternalId)} {file.DuplicateKind} {(isAmbiguous ? file.Reason : null)}";
            if (should != actual)
            {
                wrong.Add($"{expected.Path}: {should} expected, {actual} found ({file?.Reason} {file?.Detail})");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} files are not what they are:\n{string.Join('\n', wrong.Take(40))}");
        Assert.Equal(corpus.Count, files.Count);
    }

    private async Task AssertRegisteredOnceAsync(IReadOnlyList<CorpusFile> corpus, List<LibraryFile> files)
    {
        var registered = files.Where(file => file.State == LibraryFileState.Registered).ToDictionary(file => file.AssetId);
        var assets = await _lab.AssetsAsync();
        Assert.Equal(940, assets.Count);
        Assert.All(assets, asset =>
        {
            Assert.Equal(MediaAssetState.Active, asset.State);
            Assert.Equal(_lab.Media.PathOf(registered[asset.Id].RelativePath), asset.CurrentVersion!.FullPath);
            Assert.Equal(registered[asset.Id].WorkId, asset.WorkId);
        });

        // No unit has two files, and no title was made twice.
        var units = assets.SelectMany(asset => asset.UnitLinks.Select(link => link.UnitId)).ToList();
        Assert.Equal(corpus.Where(file => file.IsRegistered).Sum(file => Math.Max(file.Episodes, 1)), units.Count);
        Assert.Equal(units.Count, units.Distinct().Count());
        var works = await _lab.WorksAsync();
        Assert.Equal(corpus.Where(file => file.IsRegistered).Select(file => file.Title).Distinct().Count(), works.Count);
        Assert.All(works, work => Assert.True(work.HasAsset, $"{work.Title} is not offered."));
        foreach (var file in corpus.Where(file => file.Episodes > 0 && file.IsRegistered))
        {
            Assert.Equal(file.Episodes, registered.Values.Single(row => row.RelativePath == file.Path).UnitIds.Length);
        }
    }
}
