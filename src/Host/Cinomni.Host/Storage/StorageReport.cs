using Cinomni.Kernel.Storage;

namespace Cinomni.Host.Storage;

/// <summary>What Cinomni itself holds in an area, as the report shows it.</summary>
internal sealed record StorageUsageDto(long LogicalBytes, long PhysicalBytes, int Files);

/// <summary>One storage area. It carries a label and numbers; there is no path anywhere in it.</summary>
internal sealed record StorageAreaDto(
    string Area,
    string Label,
    string State,
    long? FreeBytes,
    long? TotalBytes,
    long FloorBytes,
    DateTimeOffset SampledAt,
    bool WritesPaused,
    DateTimeOffset? PausedSince,
    DateTimeOffset? RecoveredAt,
    bool Simulated,
    StorageUsageDto? Usage);

/// <summary>The state of the walk that adds up what Cinomni holds.</summary>
internal sealed record StorageScanDto(
    bool Running,
    DateTimeOffset? RunningSince,
    DateTimeOffset? LastCompletedAt,
    bool? Complete,
    bool? HardlinksDetected);

internal sealed record StorageRecycleDto(bool Present, int Files, long LogicalBytes, long PhysicalBytes, DateTimeOffset? OldestAt);

internal sealed record StoragePreparedDto(int Copies, long Bytes);

internal sealed record StorageTotalsDto(long LogicalBytes, long PhysicalBytes);

/// <summary>The whole storage report.</summary>
internal sealed record StorageReportDto(
    DateTimeOffset GeneratedAt,
    long FloorBytes,
    bool SimulationActive,
    StorageScanDto Scan,
    IReadOnlyList<StorageAreaDto> Areas,
    StorageRecycleDto Recycle,
    StoragePreparedDto PreparedCopies,
    StorageTotalsDto? Totals);

/// <summary>Builds the storage report from the guard's readings and the last usage walk.</summary>
internal static class StorageReport
{
    /// <summary>The stable identifier and the label an operator reads for each area.</summary>
    public static (string Id, string Label) Describe(StorageArea area) => area switch
    {
        StorageArea.Library => ("library", "Library"),
        StorageArea.Staging => ("staging", "Downloads (staging)"),
        StorageArea.Transcodes => ("transcodes", "Transcodes"),
        StorageArea.Prepared => ("prepared", "Prepared copies"),
        StorageArea.Backups => ("backups", "Backups"),
        _ => (area.ToString().ToLowerInvariant(), area.ToString()),
    };

    public static StorageReportDto Build(
        StorageGuard guard,
        StorageSimulation simulation,
        StorageUsageService usage,
        TimeProvider clock)
    {
        var reading = usage.Last;
        var snapshot = reading?.Usage;

        var areas = new List<StorageAreaDto>();
        foreach (var area in Enum.GetValues<StorageArea>())
        {
            if (guard.Status(area) is not { } status)
            {
                continue;
            }

            var (id, label) = Describe(area);
            var used = snapshot is not null && snapshot.Areas.TryGetValue(area, out var found)
                ? new StorageUsageDto(found.LogicalBytes, found.PhysicalBytes, found.Files)
                : null;

            areas.Add(new StorageAreaDto(
                id,
                label,
                status.State,
                status.FreeBytes,
                status.TotalBytes,
                status.FloorBytes,
                status.SampledAt,
                status.WritesPaused,
                status.PausedSince,
                status.RecoveredAt,
                status.Simulated,
                used));
        }

        var recycleSummary = reading?.Recycle;
        var recycle = snapshot is null
            ? new StorageRecycleDto(false, 0, 0, 0, null)
            : new StorageRecycleDto(
                snapshot.Recycle.Present,
                snapshot.Recycle.Files,
                snapshot.Recycle.LogicalBytes,
                snapshot.Recycle.PhysicalBytes,
                recycleSummary?.OldestAt);

        var preparedBytes = snapshot is not null && snapshot.Areas.TryGetValue(StorageArea.Prepared, out var prepared)
            ? prepared.LogicalBytes
            : 0;

        return new StorageReportDto(
            clock.GetUtcNow(),
            areas.Count > 0 ? areas[0].FloorBytes : 0,
            simulation.Allowed && areas.Any(area => area.Simulated),
            new StorageScanDto(
                usage.RunningSince is not null,
                usage.RunningSince,
                snapshot?.CompletedAt,
                snapshot?.Complete,
                snapshot?.HardlinksDetected),
            areas,
            recycle,
            new StoragePreparedDto(snapshot?.PreparedCopies ?? 0, preparedBytes),
            snapshot is null
                ? null
                : new StorageTotalsDto(
                    snapshot.Areas.Values.Sum(area => area.LogicalBytes) + snapshot.Recycle.LogicalBytes,
                    snapshot.Areas.Values.Sum(area => area.PhysicalBytes) + snapshot.Recycle.PhysicalBytes));
    }
}
