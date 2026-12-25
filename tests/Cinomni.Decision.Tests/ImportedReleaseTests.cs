using Cinomni.Acquisition.Contracts;
using Cinomni.Decision.Application;
using Cinomni.Decision.Contracts;
using Cinomni.Decision.Persistence;
using Cinomni.Discovery.Contracts;
using Cinomni.Discovery.Persistence;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Decision.Tests;

/// <summary>
/// A release whose name promises more than its picture has. The library says what the picture is, so the name looks
/// better than the file it left, at every search, and the same release was downloaded again each time. What it
/// turned out to be is on record, and that is what it is judged by when it is offered again.
/// </summary>
public sealed class ImportedReleaseTests : IAsyncLifetime
{
    private const string Title = "The.Matrix.1999.1080p.WEB-DL.x264-GRP";
    private const string OtherTitle = "The.Matrix.1999.1080p.WEB-DL.x264-OTHER";

    private readonly FakeLibraryQuality _library = new();
    private readonly FakeAcquisition _acquisition = new();
    private readonly Guid _film = Uuid7.New();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await DecisionTestHost.CreateAsync("cinomni_test_decision_imported_release", services =>
        {
            services.AddSingleton<ILibraryQuery>(_library);
            services.AddSingleton<IAcquisitionQuery>(_acquisition);
        });

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task What_the_library_already_has_is_not_an_upgrade_of_itself()
    {
        _library.Holding(_film, new ReleaseQuality("WebDl", "720p", null, 1));
        _acquisition.Imported(_film, "g-same");

        var evaluations = await InspectAsync("g-same");

        var evaluation = Assert.Single(evaluations);
        Assert.Equal(Verdict.RejectedPermanent, evaluation.Verdict);
        Assert.False(evaluation.IsRecommended);
        Assert.Contains(evaluation.Reasons, r => r.Rule == "BetterThanCurrent" && r.Outcome == ReasonOutcome.Pass);
        Assert.Contains(
            evaluation.Reasons, r => r.Rule == DecisionEngine.NotImportedBeforeRule && r.Outcome == ReasonOutcome.Fail);
    }

    [Fact]
    public async Task Another_release_of_the_same_quality_still_is()
    {
        _library.Holding(_film, new ReleaseQuality("WebDl", "720p", null, 1));
        _acquisition.Imported(_film, "g-same");

        // Of two equals the first guid in order is taken, so only the rule can put this one before the other.
        var evaluations = await InspectAsync(("g-same", Title), ("g-zother", OtherTitle));

        Assert.Equal("g-zother", Assert.Single(evaluations, e => e.IsRecommended).ReleaseGuid);
    }

    [Fact]
    public async Task The_same_release_is_recognised_by_its_name_under_another_guid()
    {
        _library.Holding(_film, new ReleaseQuality("WebDl", "720p", null, 1));
        _acquisition.Imported(_film, "https://a.example/1", Title);

        var evaluations = await InspectAsync(
            ("https://a.example/1?token=2", Title), ("https://b.example/7", Title.ToUpperInvariant()));

        Assert.All(evaluations, e => Assert.Equal(Verdict.RejectedPermanent, e.Verdict));
        Assert.All(evaluations, e => Assert.Contains(e.Reasons, r => r.Rule == DecisionEngine.NotImportedBeforeRule));
    }

    [Fact]
    public async Task A_release_whose_file_was_better_than_the_one_there_now_is_welcome_again()
    {
        // It was imported and lost, and a poorer one has taken its place since.
        var (good, poor) = (Uuid7.New(), Uuid7.New());
        _library
            .Registered(good, _film, new ReleaseQuality("WebDl", "1080p", null, 1))
            .Registered(poor, _film, new ReleaseQuality("Hdtv", "720p", null, 1))
            .Holding(_film, new ReleaseQuality("Hdtv", "720p", null, 1));
        _acquisition.Imported(_film, "g-good", Title, good);
        _acquisition.Imported(_film, "g-poor", "The.Matrix.1999.720p.HDTV.x264-GRP", poor);

        var evaluations = await InspectAsync("g-good");

        Assert.True(Assert.Single(evaluations).IsRecommended);
    }

    [Theory]
    [InlineData("720p", "720p", 2)]
    [InlineData("720p", "480p", 3)] // the second one is worse still, so the first is taken back, once
    [InlineData("480p", "720p", 2)]
    public async Task Two_releases_that_promise_more_than_they_are_do_not_alternate(string first, string second, int downloads)
    {
        var turnsOut = new Dictionary<string, string> { ["g-1"] = first, ["g-2"] = second };
        _library.Holding(_film, new ReleaseQuality("WebDl", "SD", null, 1));

        var taken = new List<string>();
        for (var search = 0; search < 6; search++)
        {
            var evaluations = await InspectAsync(("g-1", Title), ("g-2", OtherTitle));
            if (evaluations.SingleOrDefault(e => e.IsRecommended)?.ReleaseGuid is not { } guid)
            {
                continue;
            }

            var (asset, quality) = (Uuid7.New(), new ReleaseQuality("WebDl", turnsOut[guid], null, 1));
            _library.Registered(asset, _film, quality).Holding(_film, quality);
            _acquisition.Imported(_film, guid, guid == "g-1" ? Title : OtherTitle, asset);
            taken.Add(guid);
        }

        Assert.Equal(downloads, taken.Count);
    }

    [Fact]
    public async Task What_it_was_worth_is_unknown_until_somebody_takes_it_again()
    {
        // Imported by a version that did not record which file a release left: nothing says it was better.
        _library.Holding(_film, new ReleaseQuality("Hdtv", "720p", null, 1));
        _acquisition.Imported(_film, "g-good", Title);
        var before = Assert.Single(await InspectAsync("g-good"));

        // Chosen by hand, it left a file that is on record, and a poorer one replaced that.
        var asset = Uuid7.New();
        _library.Registered(asset, _film, new ReleaseQuality("WebDl", "1080p", null, 1));
        _acquisition.Imported(_film, "g-good", Title, asset);
        var after = Assert.Single(await InspectAsync("g-good"));

        Assert.Equal(Verdict.RejectedPermanent, before.Verdict);
        Assert.True(after.IsRecommended);
    }

    [Fact]
    public async Task It_is_welcome_again_when_its_file_is_gone()
    {
        _acquisition.Imported(_film, "g-same");

        var evaluations = await InspectAsync("g-same");

        Assert.True(Assert.Single(evaluations).IsRecommended);
    }

    [Fact]
    public async Task What_was_imported_for_another_title_says_nothing_about_this_one()
    {
        _library.Holding(_film, new ReleaseQuality("WebDl", "720p", null, 1));
        _acquisition.Imported(Uuid7.New(), "g-same");

        var evaluations = await InspectAsync("g-same");

        Assert.True(Assert.Single(evaluations).IsRecommended);
    }

    private Task<IReadOnlyList<EvaluatedCandidate>> InspectAsync(string guid) => InspectAsync((guid, Title));

    private async Task<IReadOnlyList<EvaluatedCandidate>> InspectAsync(params (string Guid, string Title)[] releases)
    {
        var searchId = Uuid7.New();
        var now = DateTimeOffset.UtcNow;
        await using var scope = _provider.CreateAsyncScope();
        var discovery = scope.ServiceProvider.GetRequiredService<DiscoveryDbContext>();
        discovery.SearchExecutions.Add(new SearchExecution
        {
            Id = searchId,
            Term = "The Matrix",
            ContentKind = "Movie",
            StartedAt = now,
            CompletedAt = now,
            ResultCount = releases.Length,
            WorkId = _film,
            RequestedUnitIds = [_film],
        });
        discovery.SearchResults.AddRange(releases.Select(release => new SearchResult
        {
            Id = Uuid7.New(),
            ExecutionId = searchId,
            FoundAt = now,
            ReleaseGuid = release.Guid,
            Title = release.Title,
            DownloadUrl = $"magnet:?xt=urn:btih:{release.Guid}",
            Protocol = ReleaseProtocol.Torrent,
            SizeBytes = 5_000_000_000,
            Seeders = 10,
            IndexerName = "Idx",
        }));
        await discovery.SaveChangesAsync();

        return await scope.ServiceProvider.GetRequiredService<DecisionEngine>().InspectSearchAsync(searchId, Uuid7.New());
    }
}
