using Cinomni.Acquisition.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Persistence;
using Cinomni.Import.Application;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Recovery.Tests;

/// <summary>
/// The one promise behind all the others, looked for instead of listed: whatever goes wrong, and in
/// whatever order, a goal ends up with its film once the world is well again, or says why it does not and
/// what it does next. Each run is a random history — disks filling up and going away, an engine that
/// cannot be reached or forgets everything, restarts, files deleted behind everybody's back, commands and
/// downloads that vanish — made from a fixed seed, so a run that fails can be repeated exactly.
/// </summary>
public sealed class GoalNeverStuckTests : IAsyncLifetime
{
    private const int Histories = 20;
    private const int TroublesPerHistory = 14;

    /// <summary>Three days of looks half an hour apart: the longest a goal waits is six hours, a few times over.</summary>
    private const int LooksToRecover = 144;

    private Installation _installation = null!;

    public async Task InitializeAsync() =>
        _installation = await Installation.CreateAsync("cinomni_test_recovery_never_stuck");

    public async Task DisposeAsync() => await _installation.DisposeAsync();

    [Fact]
    public async Task Whatever_goes_wrong_a_goal_is_met_once_the_world_is_well_again()
    {
        for (var seed = 1; seed <= Histories; seed++)
        {
            var history = new History(_installation, seed);
            await history.HappenAsync(TroublesPerHistory);
            var looks = await history.RecoverAsync(LooksToRecover);
            var goal = await _installation.GoalAsync(history.Film);

            Assert.True(
                goal.Intent.State is IntentState.Available,
                $"Seed {seed}: the goal is {goal.Intent.State} after {looks} looks "
                + $"({goal.Intent.LastFailure?.Code}). {history}");

            // Met once: one asset, one file, one announcement, however many times it was tried.
            var assets = await _installation.AssetsOfAsync(history.Film);
            Assert.True(assets.Count == 1, $"Seed {seed}: the library registered {assets.Count} assets for one film. {history}");
            var asset = assets[0];
            Assert.True(
                _installation.LibraryFiles.Count(path => path.Contains(history.Film.FileTitle, StringComparison.Ordinal)) == 1,
                $"Seed {seed}: the library holds the film more than once. {history}");
            Assert.Single(_installation.Fakes.Events.MediaAvailable, media => media.AssetId == asset.Id);
        }
    }

    /// <summary>One film, everything that happens to it, and the search that answers when its goal asks.</summary>
    private sealed class History(Installation installation, int seed)
    {
        // A fixed seed: the same history every time.
        private readonly Random _random = new(seed);
        private readonly List<string> _happened = [];
        private OfferedRelease _current = null!;

        public WantedFilm Film { get; private set; } = null!;

        public override string ToString() => string.Join(" > ", _happened);

        public async Task HappenAsync(int troubles)
        {
            Film = await installation.WantFilmAsync($"Seed Number {seed}");
            await AnswerSearchAsync();
            for (var i = 0; i < troubles; i++)
            {
                var (name, trouble) = Pick();
                _happened.Add(name);
                await trouble();
                await AssertExplainedAsync();
            }
        }

        /// <summary>Everything outside is well again; nobody touches the goal.</summary>
        /// <returns>How many looks it took.</returns>
        public async Task<int> RecoverAsync(int looks)
        {
            var fakes = installation.Fakes;
            fakes.Engine.Unreachable = false;
            fakes.Engine.RefuseAdds = false;
            fakes.MediaProbe.IsInstalled = true;
            foreach (var area in new[] { StorageArea.Library, StorageArea.Staging })
            {
                installation.Disks.Mount(area);
            }

            for (var look = 1; look <= looks; look++)
            {
                await installation.PassAsync(TimeSpan.FromMinutes(30));
                await AnswerSearchAsync();
                await FinishWhatRunsAsync();
                if ((await installation.GoalAsync(Film)).Intent.State is IntentState.Available)
                {
                    return look;
                }
            }

            return looks;
        }

        private (string Name, Func<Task> Trouble) Pick()
        {
            var fakes = installation.Fakes;
            var area = _random.Next(2) == 0 ? StorageArea.Library : StorageArea.Staging;
            return _random.Next(21) switch
            {
                0 => ("engine away", Now(() => fakes.Engine.Unreachable = true)),
                1 => ("engine back", Now(() => fakes.Engine.Unreachable = false)),
                2 => ("engine refuses", Now(() => fakes.Engine.RefuseAdds = !fakes.Engine.RefuseAdds)),
                3 => ("engine forgets", Now(fakes.Engine.ForgetEverything)),
                4 => ($"{area} full", Now(() => installation.Disks.Fill(area))),
                5 => ($"{area} away", Now(() => installation.Disks.Unmount(area))),
                6 or 7 => ($"{area} back", Now(() => installation.Disks.Mount(area))),
                8 => ("no analyser", Now(() => fakes.MediaProbe.IsInstalled = !fakes.MediaProbe.IsInstalled)),
                9 => ("restart", () => installation.RestartAsync(settle: _random.Next(2) == 0)),
                10 => ("the disk reports an error", () => WhileRunningAsync(() => installation.BreakAsync(_current, "No space left on device"))),
                11 => ("a broken torrent", () => WhileRunningAsync(() => installation.BreakAsync(_current, "invalid piece"))),
                12 => ("files deleted", LoseFilesAsync),
                13 => ("the download vanishes", VanishAsync),
                14 => ("a command is lost", LoseACommandAsync),
                15 => ("dies while importing", Now(() => fakes.FileSystem.DieAfterNextLink = true)),
                16 => ("discarded by hand", DiscardAsync),
                17 => ("attempt called off", CallOffAsync),
                18 => ("another release chosen", ChooseAnotherAsync),
                19 => ("failed commands retried", RetryFailedCommandsAsync),
                _ => ("finishes", FinishWhatRunsAsync),
            };

            Func<Task> Now(Action change) => () =>
            {
                change();
                return Task.CompletedTask;
            };
        }

        /// <summary>
        /// Lets a little time pass and holds the goal to its word: one that is not met says what it does next,
        /// and one that failed says why.
        /// </summary>
        private async Task AssertExplainedAsync()
        {
            await installation.PassAsync(TimeSpan.FromMinutes(_random.Next(1, 90)));
            await AnswerSearchAsync();
            var goal = (await installation.GoalAsync(Film)).Intent;
            var explained = goal.State switch
            {
                IntentState.Available => true,
                IntentState.Exhausted => goal.LastFailure is not null,
                _ => goal.NextAction is not GoalAction.None,
            };
            Assert.True(explained, $"Seed {seed}: a goal {goal.State} says nothing about what it does next. {this}");
        }

        /// <summary>What Monitoring and Decision do between them: another release, once the goal's wait is over.</summary>
        private async Task AnswerSearchAsync()
        {
            var goal = (await installation.GoalAsync(Film)).Intent;
            if (goal.State is IntentState.Searching && goal.NextActionAt is null)
            {
                _current = await installation.OfferAndChooseAsync(Film);
            }
        }

        private async Task FinishWhatRunsAsync()
        {
            if (!installation.Disks.Check(StorageArea.Staging).Allowed)
            {
                return; // nothing finishes on a disk that takes no writes
            }

            await WhileRunningAsync(() => installation.FinishAsync(_current));
        }

        private Task WhileRunningAsync(Func<Task> report) =>
            !installation.Fakes.Engine.Unreachable && installation.Fakes.Engine.IsRunning(_current.DownloadUrl)
                ? report()
                : Task.CompletedTask;

        private async Task LoseFilesAsync()
        {
            var task = await FindDownloadAsync();
            if (task?.ContentPath is { } content)
            {
                installation.Fakes.FileSystem.LoseContent(content);
            }
        }

        private async Task VanishAsync()
        {
            if (await FindDownloadAsync() is not { } task)
            {
                return;
            }

            await installation.InScopeAsync(services => services.GetRequiredService<DownloadsDbContext>()
                .Tasks.Where(t => t.Id == task.Id).ExecuteDeleteAsync());
        }

        /// <summary>A command that never ran and never said so, as if its row had been damaged.</summary>
        private Task LoseACommandAsync() => installation.InScopeAsync(services =>
            services.GetRequiredService<OperationsDbContext>().Commands
                .Where(c => c.State == CommandState.Queued)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.State, CommandState.Failed)));

        private async Task DiscardAsync()
        {
            var task = await FindDownloadAsync();
            var job = (await installation.Driver.ImportJobsAsync()).SingleOrDefault(j => j.DownloadTaskId == task?.Id);
            if (job is { CanDiscard: true })
            {
                await installation.InScopeAsync(services => services.GetRequiredService<ImportActions>()
                    .RequestDiscardAsync(job.Id, deleteFiles: _random.Next(2) == 0, actorId: null));
                await installation.Driver.DrainAsync();
            }
        }

        /// <summary>An administrator stops what is going on; the goal is not left waiting on a transfer nobody wants.</summary>
        private async Task CallOffAsync()
        {
            var goal = (await installation.GoalAsync(Film)).Intent;
            await installation.InScopeAsync(services => services.GetRequiredService<IAcquisitionCommands>()
                .CancelAttemptAsync(goal.Id.Value, excludeRelease: _random.Next(2) == 0));
            await installation.Driver.DrainAsync();
        }

        /// <summary>An administrator picks a release by hand, whatever the goal is doing.</summary>
        private async Task ChooseAnotherAsync()
        {
            // A film that is already there is replaced by choosing, which is an upgrade and its own story.
            if ((await installation.GoalAsync(Film)).Intent.State is IntentState.Available)
            {
                return;
            }

            var chosen = installation.Offer(Film);
            var cleared = await installation.InScopeAsync(async services =>
            {
                var way = await services.GetRequiredService<IGoalChoice>().ClearTheWayAsync(Film.TargetId);
                if (way.IsSuccess)
                {
                    await services.GetRequiredService<IAcquisitionCommands>().SelectCandidateAsync(
                        Uuid7.New(), Film.TargetId, chosen.Guid, chosen.DownloadUrl, [Film.WorkId], chosenByHand: true);
                }

                return way.IsSuccess;
            });
            await installation.Driver.DrainAsync();
            if (cleared)
            {
                _current = chosen;
            }
        }

        /// <summary>An administrator gives whatever failed another set of attempts.</summary>
        private async Task RetryFailedCommandsAsync()
        {
            await installation.InScopeAsync(async services =>
            {
                var retry = services.GetRequiredService<FailedCommandRetry>();
                var failed = await services.GetRequiredService<OperationsDbContext>().Commands.AsNoTracking()
                    .Where(c => c.State == CommandState.Failed).Select(c => c.Id).ToListAsync();
                foreach (var id in failed)
                {
                    await retry.RetryAsync(id, actorId: null);
                }
            });
            await installation.Driver.DrainAsync();
        }

        private Task<DownloadTask?> FindDownloadAsync() => installation.InScopeAsync(services =>
            services.GetRequiredService<DownloadsDbContext>().Tasks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.DownloadUrl == _current.DownloadUrl));
    }
}
