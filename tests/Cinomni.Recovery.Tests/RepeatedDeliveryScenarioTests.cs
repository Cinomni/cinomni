using System.Text.Json;
using Cinomni.Acquisition.Contracts;
using Cinomni.Acquisition.Messaging;
using Cinomni.Downloads.Messaging;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Kernel.Results;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// The queue and the outbox promise "at least once", so every command and every event has to bear being
/// handed out twice. An installation lives through waits, failures and everything an administrator can do
/// to an import; then all it ever queued or published is delivered again, and nothing may move.
/// </summary>
public sealed class RepeatedDeliveryScenarioTests : IAsyncLifetime
{
    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_repeated");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task Delivering_a_whole_history_again_changes_nothing()
    {
        // Arrange — one film for each thing that can happen to an import.
        var waited = await _installation.WantFilmAsync("Waited For The Disk");
        var retried = await _installation.WantFilmAsync("Retried By Hand");
        var rematched = await _installation.WantFilmAsync("Rematched By Hand");
        var discarded = await _installation.WantFilmAsync("Discarded By Hand");
        var replaced = await _installation.WantFilmAsync("Replaced After Failing");
        _installation.Disks.Fill(StorageArea.Staging);
        await _installation.PassAsync(TimeSpan.FromMinutes(1));
        _installation.Disks.MakeRoom(StorageArea.Staging);

        var releases = new Dictionary<WantedFilm, OfferedRelease>();
        foreach (var film in new[] { rematched, waited, retried, discarded })
        {
            releases[film] = _installation.Offer(film);
            if (film == rematched)
            {
                _installation.Fakes.FileSystem.FailVerifyFor($"{releases[film].TorrentName}.mkv");
            }

            await _installation.ChooseAsync(film, releases[film]);
            await _installation.FinishAsync(releases[film]);
            _installation.Disks.Fill(StorageArea.Library);
        }

        var dead = await _installation.OfferAndChooseAsync(replaced);
        await _installation.BreakAsync(dead, "the pieces of this torrent do not add up");
        await _installation.PassAsync(TimeSpan.FromMinutes(5));

        // Act — what an administrator does, and what goes on by itself.
        await AskAsync(releases[discarded], (actions, job) => actions.RequestDiscardAsync(job, deleteFiles: true, actorId: null));
        _installation.Disks.MakeRoom(StorageArea.Library);
        _installation.Fakes.FileSystem.ClearFailures();
        await AskAsync(releases[retried], (actions, job) => actions.RequestRetryAsync(job, actorId: null));
        var file = Assert.Single((await _installation.ImportOfAsync(releases[rematched])).Matches).Seq;
        await AskAsync(releases[rematched], (actions, job) =>
            actions.RequestRematchAsync(job, [new RematchedFile(file, [rematched.WorkId])], actorId: null));

        await _installation.PassAsync(TimeSpan.FromHours(1), looks: 2);
        var alive = await _installation.OfferAndChooseAsync(replaced);
        await _installation.FinishAsync(alive);
        await _installation.PassAsync(TimeSpan.FromHours(1));

        foreach (var film in new[] { waited, retried, rematched, replaced })
        {
            Assert.Equal(IntentState.Available, (await _installation.GoalAsync(film)).Intent.State);
        }

        Assert.Equal(ImportJobState.Rejected, (await _installation.ImportOfAsync(releases[discarded])).State);

        // Every command that this scenario is about was in that history.
        await AssertWasQueuedAsync(
            AcquisitionCommandNames.SuperviseGoals, DownloadCommandNames.CheckStorage, DownloadCommandNames.DiscardFiles,
            ImportCommandNames.RedriveDueImports, ImportCommandNames.StandDownImports, ImportCommandNames.RetryImportByHand,
            ImportCommandNames.RematchImport, ImportCommandNames.DiscardImport);

        // Act — all of it again, twice, with a restart in between.
        var before = await DescribeAsync();
        await _installation.DeliverEverythingAgainAsync();
        await _installation.RestartAsync();
        await _installation.DeliverEverythingAgainAsync();

        // Assert
        Assert.Equal(before, await DescribeAsync());
    }

    private async Task AskAsync(OfferedRelease release, Func<ImportActions, Guid, Task<Result>> action)
    {
        var job = await _installation.ImportOfAsync(release);
        var answer = await _installation.InScopeAsync(services =>
            action(services.GetRequiredService<ImportActions>(), job.Id));
        Assert.True(answer.IsSuccess, answer.IsSuccess ? null : answer.Error.Message);
        await _installation.Driver.DrainAsync();
    }

    private async Task AssertWasQueuedAsync(params string[] names)
    {
        var queued = await _installation.InScopeAsync(services =>
            services.GetRequiredService<OperationsDbContext>().Commands.Select(c => c.CommandType).Distinct().ToListAsync());
        Assert.All(names, name => Assert.Contains(name, queued));
    }

    /// <summary>
    /// Everything a person could tell apart: what each part believes, what happened to it, what is on the
    /// disk, what the engine holds and was asked for, what was announced and what was recorded.
    /// </summary>
    private async Task<string> DescribeAsync()
    {
        var goals = await _installation.InScopeAsync(async services =>
        {
            var query = services.GetRequiredService<IAcquisitionQuery>();
            var described = new List<object>();
            foreach (var goal in (await query.ListAsync()).OrderBy(g => g.Id.Value))
            {
                var detail = (await query.GetAsync(goal.Id.Value))!;
                described.Add(new { goal.State, goal.AttemptCount, goal.NextAction, detail.Attempts, detail.History });
            }

            return described;
        });
        var (events, audit) = await _installation.InScopeAsync(async services =>
        {
            var operations = services.GetRequiredService<OperationsDbContext>();
            return (
                await operations.Outbox.GroupBy(m => m.EventType).OrderBy(g => g.Key)
                    .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(),
                await operations.AdminAudit.CountAsync());
        });

        return JsonSerializer.Serialize(
            new
            {
                goals,
                downloads = (await _installation.Driver.DownloadTasksAsync()).Select(t => new
                {
                    t.Id, t.State, t.DeletesFilesAfterSeeding, History = t.History.OrderBy(h => h.Seq).Select(h => h.Trigger),
                }),
                imports = (await _installation.Driver.ImportJobsAsync()).Select(j => new
                {
                    j.Id, j.State, j.ReasonCode, History = j.History.OrderBy(h => h.Seq).Select(h => h.Trigger),
                    Files = j.Matches.OrderBy(m => m.Seq).Select(m => new { m.State, m.TargetPath, m.AssetId }),
                }),
                assets = (await _installation.Driver.AssetsAsync()).OrderBy(a => a.Id).Select(a => new { a.Id, a.WorkId, Versions = a.Versions.Count }),
                library = _installation.LibraryFiles,
                links = _installation.Fakes.FileSystem.Linked.Count,
                setAside = _installation.Fakes.FileSystem.Moved,
                deleted = _installation.Fakes.FileSystem.Deleted,
                torrents = _installation.Fakes.Engine.Adds.Select(add => add.ResolvedInfoHash).Distinct(),
                events,
                audit,
            },
            new JsonSerializerOptions { WriteIndented = true });
    }
}
