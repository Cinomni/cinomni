using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Diagnostics;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Application;

/// <summary>
/// Turns "where is the traffic actually going" into a durable decision about the downloads.
/// <para>
/// The observation is an out-of-process call and happens <b>before</b> the unit of work; the state
/// row, the held tasks and the integration event are then written together in one transaction, so an
/// installation can never end up with downloads held and no record of why, or an event announcing a
/// hold that never happened.
/// </para>
/// <para>
/// It acts on <b>transitions</b>, not on observations. The job runs on a short cadence and an event
/// per poll would be a notification every thirty seconds for one outage; the hysteresis counters on
/// the state row are what turn a stream of observations into the two facts an operator cares about.
/// </para>
/// </summary>
public sealed class TunnelWatchService(
    DownloadsDbContext dbContext,
    IUnitOfWork unitOfWork,
    IEventBus eventBus,
    ITorrentEngine engine,
    DownloadHolds holds,
    TunnelOptions options,
    ILogger<TunnelWatchService> logger)
{
    /// <summary>
    /// One cycle: observe, fold the observation into the streaks, and act if a threshold was crossed.
    /// Safe to run again immediately — a cycle that changes nothing writes only the streak counters.
    /// </summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;

        if (!options.IsConfigured)
        {
            // The release path runs before the short-circuit, not after it. An installation that
            // removes the tunnel while an outage is in progress — the documented way back to a direct
            // connection — would otherwise leave every held download stopped for good: nothing else in
            // the system clears a network hold, and a held task still counts as in flight, so the next
            // acquisition attaches to a task that can never run. Turning the guard off has to be able
            // to let go of what the guard was holding.
            await ReleaseAbandonedHoldAsync(now, cancellationToken);
            return;
        }

        // Outside the transaction: this is a gRPC call to another process and it can hang, fail or
        // answer that it does not implement the question.
        var observation = await ObserveAsync(now, cancellationToken);

        var state = await LoadOrCreateStateAsync(now, cancellationToken);
        state.Observe(observation.Verified, observation.Reason, DeviceOf(observation), observation.ObservedAt, now);

        var action = Decide(state);
        if (action is TunnelAction.None)
        {
            await unitOfWork.ExecuteAsync(dbContext.SaveChangesAsync, cancellationToken);
            return;
        }

        if (action is TunnelAction.Hold)
        {
            await HoldAsync(state, observation, now, cancellationToken);
            return;
        }

        await ReleaseAsync(state, now, cancellationToken);
    }

    /// <summary>What a state row has just earned, given the configured policy and thresholds.</summary>
    private enum TunnelAction
    {
        None = 0,
        Hold = 1,
        Release = 2,
    }

    /// <summary>
    /// The policy applied to the streaks. Pure: it reads the row and the options and decides nothing
    /// about the world, which is what makes each mode testable on its own.
    /// </summary>
    private TunnelAction Decide(TunnelStateRecord state)
    {
        // Ignore observes and reports and never takes a hold. It is still worth observing: the
        // operator asked to be able to see this, they just did not ask Cinomni to act on it. What it
        // must still do is *lift* a hold this installation already has — an operator who weakens the
        // policy mid-outage (which is exactly what the drop drill's negative control asks for) would
        // otherwise strand every held download with no way back short of editing the database.
        if (options.LossPolicy is TunnelLossPolicy.Ignore)
        {
            return state.Holding ? TunnelAction.Release : TunnelAction.None;
        }

        if (!state.Holding && state.UnverifiedStreak >= EffectiveUnverifiedThreshold())
        {
            return TunnelAction.Hold;
        }

        if (state.Holding && state.VerifiedStreak >= options.VerifiedThreshold)
        {
            return TunnelAction.Release;
        }

        return TunnelAction.None;
    }

    /// <summary>
    /// How many failed observations it takes to hold, which is where <c>Block</c> and
    /// <c>PauseAndAlert</c> genuinely differ.
    /// <para>
    /// Under <c>Block</c> the first failed observation is enough. That is the fail-closed reading of
    /// "the VPN is unavailable": every observation that is not a verification — including one that
    /// could not be taken, because an unreachable sidecar is not evidence of safety — stops the
    /// traffic immediately, and the cost of being wrong is a pause that lifts on the next poll.
    /// Under <c>PauseAndAlert</c> the configured threshold applies, so a single blip is absorbed and
    /// only a sustained failure holds. That is the trade an operator makes when they choose it.
    /// </para>
    /// </summary>
    private int EffectiveUnverifiedThreshold() =>
        options.LossPolicy is TunnelLossPolicy.Block ? 1 : options.UnverifiedThreshold;

    /// <summary>
    /// Whether egress verifies <b>now</b>, asked of the engine that is running now and qualified by the
    /// same rules as every watch cycle. Records nothing: it is for a caller about to put a transfer
    /// back on the network outside a cycle — after a sidecar restart the verdict on record can describe
    /// the process that just died. True when the guard does not act, since there is nothing to verify.
    /// </summary>
    public async Task<bool> VerifiesNowAsync(CancellationToken cancellationToken = default) =>
        !options.GuardActs || (await ObserveAsync(DateTimeOffset.UtcNow, cancellationToken)).Verified;

    /// <summary>
    /// One observation that cannot fail. The engine contract already promises this, and this is the
    /// belt: an exception escaping here would abort the cycle <b>before</b> the streak was touched, so
    /// no hold would ever be declared and the surface would keep showing the last good verdict — an
    /// engine that cannot answer would present as an installation that is fine.
    /// </summary>
    private async Task<TunnelObservation> ObserveAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            return Qualify(await engine.ObserveTunnelAsync(cancellationToken), now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The egress observation could not be taken; treating it as unverified.");
            return TunnelObservation.Unreachable(options.Device, now);
        }
    }

    /// <summary>
    /// Second-guesses an answer that arrived intact, because two ways this guard fails leave the
    /// answer itself looking perfectly healthy.
    /// <para>
    /// The first is age. The sidecar reports when it looked, not when it was asked, so a guard thread
    /// that stopped observing keeps publishing its last verdict for as long as the process lives. An
    /// observation older than a few polls is not a fresh verification, it is a recording of one.
    /// </para>
    /// <para>
    /// The second is divergence. The two halves of this kill-switch are configured separately, and a
    /// sidecar enforcing a weaker policy — or watching a different interface — is one that will not
    /// stop its own traffic when this backend believes it has. That is on the wire in every
    /// observation and must be read rather than discarded.
    /// </para>
    /// </summary>
    private TunnelObservation Qualify(TunnelObservation observation, DateTimeOffset now)
    {
        if (!observation.Verified)
        {
            return observation; // already unverified: the observed cause is the more useful one
        }

        if (now - observation.ObservedAt > options.MaxObservationAge)
        {
            return Unverified(observation, TunnelObservationReasons.ObservationStale);
        }

        if (IsWeakerPolicy(observation.Policy))
        {
            return Unverified(observation, TunnelObservationReasons.PolicyDivergent);
        }

        return IsDifferentDevice(observation.TunnelDevice)
            ? Unverified(observation, TunnelObservationReasons.DeviceDivergent)
            : observation;
    }

    /// <summary>The same observation, told as the failure it actually is.</summary>
    private static TunnelObservation Unverified(TunnelObservation observation, string reason) =>
        observation with
        {
            TunnelUp = false,
            DefaultRouteViaTunnel = false,
            EgressIdentityMatches = false,
            Reason = reason,
        };

    /// <summary>
    /// Whether the sidecar reported enforcing something weaker than this installation configured. An
    /// unrecognised or absent value is not treated as divergence: it is a sidecar that does not report
    /// its policy, which the observation's own failure modes already cover.
    /// </summary>
    private bool IsWeakerPolicy(string reported) =>
        RankOf(reported) is { } rank && rank > (int)options.LossPolicy;

    private bool IsDifferentDevice(string reported) =>
        reported.Length > 0
        && options.Device.Length > 0
        && !string.Equals(reported, options.Device, StringComparison.Ordinal);

    /// <summary>
    /// The reported policy as its strength, or null when it is not one of the three. The numbers are
    /// <see cref="TunnelLossPolicy"/>'s own, which are ordered strongest to weakest by design, and the
    /// spellings are the ones the sidecar accepts for the single shared setting.
    /// </summary>
    private static int? RankOf(string policy) =>
        policy.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Trim()
            .ToLowerInvariant() switch
        {
            "block" => (int)TunnelLossPolicy.Block,
            "pauseandalert" => (int)TunnelLossPolicy.PauseAndAlert,
            "ignore" => (int)TunnelLossPolicy.Ignore,
            _ => null,
        };

    private async Task HoldAsync(
        TunnelStateRecord state,
        TunnelObservation observation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var sequence = state.BeginHold(now);
        if (sequence is not { } declared)
        {
            await unitOfWork.ExecuteAsync(dbContext.SaveChangesAsync, cancellationToken);
            return;
        }

        // Untracked on purpose: the aggregate decides the transition and writes its own history line,
        // and the row itself is then updated under a predicate (see DownloadHolds.WriteAsync) rather than from this
        // snapshot. The snapshot is minutes old by database standards — an observation with a deadline
        // was taken before it — and another writer owns the same rows.
        var candidates = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .Where(t => DownloadHolds.InFlightStates.Contains(t.State) && t.NetworkHoldSince == null)
            .ToListAsync(cancellationToken);

        var pending = new List<PendingHoldChange>();
        foreach (var task in candidates)
        {
            var read = PendingHoldChange.Read(task);
            if (!task.HoldForNetwork(observation.Reason, now))
            {
                continue;
            }

            pending.Add(read);
        }

        var moved = await holds.WriteAsync(pending, cancellationToken, async (token, count) =>
        {
            logger.LogWarning(
                "Torrent egress is not verified ({Reason}); holding {HeldCount} download(s) under the {Policy} policy.",
                observation.Reason,
                count,
                options.LossPolicy);
            // An installation that opted into a tunnel and is now running held is the state that matters
            // most in this module, and until now it was only visible to somebody reading the interface.
            // The device name is not a tag: it is local network configuration.
            DownloadsMetrics.RecordTunnelTransition("held");
            await eventBus.PublishAsync(
                new TunnelEgressLost(declared, observation.Reason, count, options.LossPolicy.ToString()),
                token);
        });

        await holds.StopAtTheEngineAsync(DownloadHolds.StateChanged(moved), cancellationToken);
    }

    private async Task ReleaseAsync(TunnelStateRecord state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var sequence = state.EndHold(now);
        if (sequence is not { } declared)
        {
            await unitOfWork.ExecuteAsync(dbContext.SaveChangesAsync, cancellationToken);
            return;
        }

        var candidates = await dbContext.Tasks
            .AsNoTracking()
            .Include(t => t.History)
            .Where(t => t.NetworkHoldSince != null)
            .ToListAsync(cancellationToken);

        var pending = new List<PendingHoldChange>();
        foreach (var task in candidates)
        {
            var read = PendingHoldChange.Read(task);
            if (!task.ReleaseNetworkHold(now))
            {
                continue;
            }

            pending.Add(read);
        }

        var moved = await holds.WriteAsync(pending, cancellationToken, async (token, count) =>
        {
            logger.LogInformation(
                "Torrent egress is verified again; released {ReleasedCount} held download(s).",
                count);
            DownloadsMetrics.RecordTunnelTransition("released");
            await eventBus.PublishAsync(new TunnelEgressRestored(declared, count), token);
        });

        await holds.StartAtTheEngineAsync(DownloadHolds.StateChanged(moved), cancellationToken);
    }

    /// <summary>
    /// Lets go of a hold this installation can no longer justify, because the tunnel it was watching
    /// is no longer configured. Nothing is created: an installation that never had a tunnel has no
    /// row, reads one indexed key per cycle and does nothing at all.
    /// </summary>
    private async Task ReleaseAbandonedHoldAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = await dbContext.TunnelState
            .FirstOrDefaultAsync(x => x.Id == TunnelStateRecord.SingletonId, cancellationToken);
        if (state is not { Holding: true })
        {
            return;
        }

        logger.LogWarning(
            "The tunnel guard is no longer configured while downloads were held; releasing them. "
            + "Torrent traffic now leaves over this machine's own connection.");
        state.Observe(
            verified: false,
            TunnelObservationReasons.GuardRemoved,
            state.TunnelDevice,
            now,
            now);
        await ReleaseAsync(state, now, cancellationToken);
    }

    /// <summary>
    /// The state row, created on first use. Not seeded by the migration on purpose: a seeded row
    /// would claim an observation that never happened, and "not yet observed" is a real state an
    /// operator should be able to see on a freshly started installation.
    /// </summary>
    private async Task<TunnelStateRecord> LoadOrCreateStateAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = await dbContext.TunnelState
            .FirstOrDefaultAsync(x => x.Id == TunnelStateRecord.SingletonId, cancellationToken);
        if (state is not null)
        {
            return state;
        }

        state = TunnelStateRecord.Initial(now);
        dbContext.TunnelState.Add(state);
        return state;
    }

    /// <summary>
    /// Which device to record. The sidecar's own answer wins when it has one — it is the process that
    /// actually bound the socket — and the configured name is the fallback for an observation that
    /// could not be taken at all.
    /// </summary>
    private string DeviceOf(TunnelObservation observation) =>
        observation.TunnelDevice.Length > 0 ? observation.TunnelDevice : options.Device;
}
