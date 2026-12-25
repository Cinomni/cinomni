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
/// better than the file it left, at every search, and the same release was downloaded again each time.
/// </summary>
public sealed class ImportedReleaseTests : IAsyncLifetime
{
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

        var evaluations = await InspectAsync("g-same", "g-other");

        Assert.Equal("g-other", Assert.Single(evaluations, e => e.IsRecommended).ReleaseGuid);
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

    private async Task<IReadOnlyList<EvaluatedCandidate>> InspectAsync(params string[] guids)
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
            ResultCount = guids.Length,
            WorkId = _film,
            RequestedUnitIds = [_film],
        });
        discovery.SearchResults.AddRange(guids.Select(guid => new SearchResult
        {
            Id = Uuid7.New(),
            ExecutionId = searchId,
            FoundAt = now,
            ReleaseGuid = guid,
            Title = "The.Matrix.1999.1080p.WEB-DL.x264-GRP",
            DownloadUrl = $"magnet:?xt=urn:btih:{guid}",
            Protocol = ReleaseProtocol.Torrent,
            SizeBytes = 5_000_000_000,
            Seeders = 10,
            IndexerName = "Idx",
        }));
        await discovery.SaveChangesAsync();

        return await scope.ServiceProvider.GetRequiredService<DecisionEngine>().InspectSearchAsync(searchId, Uuid7.New());
    }
}
