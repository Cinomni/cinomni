using System.Collections.Concurrent;
using Cinomni.Host.Health;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Settings;

namespace Cinomni.Host.Storage;

/// <summary>What the guard currently thinks of one area, for the report and the diagnostics.</summary>
/// <param name="Area">The area.</param>
/// <param name="State">One of <c>Unknown</c>, <c>Ample</c>, <c>Low</c>, <c>Missing</c>, <c>Unreadable</c>.</param>
/// <param name="FreeBytes">Free bytes, real or simulated; <c>null</c> when unknown.</param>
/// <param name="TotalBytes">Size of the volume; <c>null</c> when unknown.</param>
/// <param name="FloorBytes">The floor in force.</param>
/// <param name="SampledAt">When the volume was last measured.</param>
/// <param name="WritesPaused">Whether the guard is refusing writes at the moment.</param>
/// <param name="PausedSince">When it began refusing, while it does.</param>
/// <param name="RecoveredAt">When it last stopped refusing.</param>
/// <param name="Simulated">Whether the free space is a drill's number and not the volume's own.</param>
internal sealed record StorageAreaStatus(
    StorageArea Area,
    string State,
    long? FreeBytes,
    long? TotalBytes,
    long FloorBytes,
    DateTimeOffset SampledAt,
    bool WritesPaused,
    DateTimeOffset? PausedSince,
    DateTimeOffset? RecoveredAt,
    bool Simulated);

/// <summary>
/// The Host's <see cref="IStorageGuard"/>: the sampler's last readings, the live floor, and a small state
/// machine per area so a volume near its floor does not flap.
/// <para>
/// Nothing here touches a disk. A reading older than <see cref="RefreshAfter"/> starts a new measurement
/// in the background and the call goes on with the reading it has; a reading older than the sampler's
/// stale bound is reported as unreadable instead of being trusted. See <see cref="StorageHysteresis"/>
/// for when a paused area is resumed.
/// </para>
/// </summary>
internal sealed class StorageGuard(
    StorageSpaceSampler sampler,
    ILiveOptions<StorageOptions> options,
    StorageSimulation simulation,
    TimeProvider clock,
    ReservedFolderStatus? reserved = null) : IStorageGuard
{
    /// <summary>How old a reading may be before a call asks for a new one.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<StorageArea, AreaMemory> _memory = new();

    public StorageVerdict Check(StorageArea area, long neededBytes = 0) => Evaluate(area, neededBytes).Verdict;

    /// <summary>The state of one area, for the operator's report; <c>null</c> when this composition has no such root.</summary>
    public StorageAreaStatus? Status(StorageArea area) => Evaluate(area, 0).Status;

    private (StorageVerdict Verdict, StorageAreaStatus? Status) Evaluate(StorageArea area, long neededBytes)
    {
        var configuredFloor = options.Current.MinFreeBytes;

        if (sampler.RootFor(area) is not { } root)
        {
            // Nothing watches this area here — a composition without the module that owns it. A guard
            // that refused for lack of a reading would make a missing feature look like a full disk.
            return (new StorageVerdict(true, StorageReasons.Ok, null, configuredFloor), null);
        }

        var now = clock.GetUtcNow();
        sampler.RefreshIfOlderThan(root.Name, now, RefreshAfter);

        var snapshot = sampler.Snapshot(root.Name)!;
        var floor = snapshot.FloorBytes;
        var simulated = simulation.FreeBytesFor(area);
        var memory = _memory.GetOrAdd(area, _ => new AreaMemory());

        lock (memory)
        {
            var stale = now - snapshot.TakenAt > StorageSpaceSampler.StaleAfter;

            if (reserved?.Find(root.Path) is not null)
            {
                return Answer(false, StorageReasons.InLibraryFolder, null);
            }

            if (simulated is null && snapshot.State == StorageSpaceState.Missing && !stale)
            {
                return Answer(false, StorageReasons.Missing, null);
            }

            if (simulated is null && (stale || snapshot.State == StorageSpaceState.Unreadable))
            {
                // Cannot tell, which is not the same as full: let the write go and say why.
                return Answer(true, StorageReasons.Unreadable, null);
            }

            if (simulated is null && snapshot.State == StorageSpaceState.Unknown)
            {
                return Answer(true, StorageReasons.Ok, null);
            }

            var free = simulated ?? snapshot.FreeBytes!.Value;
            var paused = StorageHysteresis.NextPaused(memory.Paused, free, floor);
            if (paused != memory.Paused)
            {
                memory.Paused = paused;
                if (paused)
                {
                    memory.PausedSince = now;
                }
                else
                {
                    memory.PausedSince = null;
                    memory.RecoveredAt = now;
                }
            }

            if (paused)
            {
                return Answer(false, StorageReasons.BelowFloor, free);
            }

            return neededBytes > 0 && free - neededBytes < floor
                ? Answer(false, StorageReasons.WouldNotFit, free)
                : Answer(true, StorageReasons.Ok, free);

            (StorageVerdict, StorageAreaStatus?) Answer(bool allowed, string reason, long? freeBytes)
            {
                var state = simulated is not null
                    ? (freeBytes < floor ? StorageSpaceState.Low : StorageSpaceState.Ample)
                    : snapshot.State;
                if (stale && simulated is null)
                {
                    state = StorageSpaceState.Unreadable;
                }

                // Writes stay paused until free space is back to the floor plus the margin, so the card must
                // not say "enough room" for a volume that is still refusing them.
                if (memory.Paused && state == StorageSpaceState.Ample)
                {
                    state = StorageSpaceState.Low;
                }

                return (
                    new StorageVerdict(allowed, reason, freeBytes ?? snapshot.FreeBytes, floor),
                    new StorageAreaStatus(
                        area,
                        state.ToString(),
                        freeBytes ?? snapshot.FreeBytes,
                        snapshot.TotalBytes,
                        floor,
                        snapshot.TakenAt,
                        memory.Paused,
                        memory.PausedSince,
                        memory.RecoveredAt,
                        simulated is not null));
            }
        }
    }

    private sealed class AreaMemory
    {
        public bool Paused { get; set; }

        public DateTimeOffset? PausedSince { get; set; }

        public DateTimeOffset? RecoveredAt { get; set; }
    }
}
