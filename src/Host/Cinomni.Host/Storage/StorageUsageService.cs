using Cinomni.Host.Health;
using Cinomni.Import.Application;
using Cinomni.Kernel.Storage;

namespace Cinomni.Host.Storage;

/// <summary>The last walk over the storage areas, plus the recycle folder's own summary.</summary>
internal sealed record StorageUsageReading(StorageUsageSnapshot Usage, RecycleSummary Recycle);

/// <summary>
/// Keeps the last storage-usage walk and runs the next one: on a slow cadence, and when an administrator
/// asks. One walk at a time, never on the request path, bounded in time and cancelled with the host.
/// </summary>
internal sealed class StorageUsageService(
    StorageSpaceSampler sampler,
    RecycleFolder? recycle,
    TimeProvider clock,
    ILogger<StorageUsageService> logger)
{
    /// <summary>How long one walk may take before it reports what it has seen so far.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMinutes(2);

    private readonly Lock _lock = new();
    private StorageUsageReading? _last;
    private Task? _running;
    private DateTimeOffset? _runningSince;

    /// <summary>How long a walk may take. Overridden by a test.</summary>
    public TimeSpan Budget { get; init; } = DefaultBudget;

    public StorageUsageReading? Last
    {
        get
        {
            lock (_lock)
            {
                return _last;
            }
        }
    }

    /// <summary>When the walk that is running began, or <c>null</c> when none is.</summary>
    public DateTimeOffset? RunningSince
    {
        get
        {
            lock (_lock)
            {
                return _running is { IsCompleted: false } ? _runningSince : null;
            }
        }
    }

    /// <summary>
    /// Starts a walk unless one is already running. Returns the walk in progress either way, so a caller
    /// that wants to wait can; the request that asked does not.
    /// </summary>
    public Task Start(CancellationToken stopping)
    {
        lock (_lock)
        {
            if (_running is { IsCompleted: false } running)
            {
                return running;
            }

            _runningSince = clock.GetUtcNow();
            _running = Task.Run(() => Walk(stopping), CancellationToken.None);
            return _running;
        }
    }

    private void Walk(CancellationToken stopping)
    {
        try
        {
            var roots = sampler.Roots
                .Where(root => root.Area is not null)
                .GroupBy(root => root.Area!.Value)
                .ToDictionary(group => group.Key, group => group.First().Path);

            var recycleRoot = recycle?.Locate();
            var usage = StorageUsageScanner.Scan(roots, recycleRoot, clock, Budget, stopping);
            var summary = recycle?.Summarize(stopping) ?? new RecycleSummary(false, 0, 0, null);

            lock (_lock)
            {
                _last = new StorageUsageReading(usage, summary);
            }
        }
        catch (OperationCanceledException)
        {
            // The host is stopping; whatever was last read stays.
        }
        catch (Exception failure)
        {
            // A walk that fails must not take a thread-pool thread's exception into the void: say so and
            // keep the previous reading, which is still the best the report has.
            logger.LogWarning(failure, "The storage usage walk failed; the previous reading is kept.");
        }
    }
}

/// <summary>Runs <see cref="StorageUsageService"/> on a slow cadence.</summary>
internal sealed class StorageUsageHostedService(StorageUsageService usage) : BackgroundService
{
    /// <summary>Soon after startup, so the report has numbers once the application has settled.</summary>
    private static readonly TimeSpan FirstWalkDelay = TimeSpan.FromSeconds(45);

    /// <summary>Slow on purpose: a walk reads the metadata of every file the application owns.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstWalkDelay, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                await usage.Start(stoppingToken);
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down between two walks is the normal way this ends.
        }
    }
}
