using Cinomni.Host.Health;
using Cinomni.Host.Storage;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Host.Tests;

/// <summary>
/// The storage guard: what it allows, when it stops allowing it, and that it does not flap. The sampler
/// is driven with an injected probe and a clock the test owns, so every transition is exact and nothing
/// waits for a disk.
/// </summary>
public sealed class StorageGuardTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_hysteresis_margin_scales_with_the_floor_and_is_bounded()
    {
        Assert.Equal(1024 * 1024, StorageHysteresis.Margin(0));
        Assert.Equal(1024 * 1024, StorageHysteresis.Margin(1024));
        Assert.Equal(512 * 1024 * 1024, StorageHysteresis.Margin(5 * Gib));
        Assert.Equal(Gib, StorageHysteresis.Margin(500 * Gib));
    }

    [Fact]
    public async Task A_volume_inside_the_margin_is_not_reported_as_having_enough_room_while_writes_are_paused()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 20 * Gib);
        await fixture.SampleAsync();
        fixture.Free = 5 * Gib - 1;
        await fixture.SampleAsync();
        Assert.False(fixture.Guard.Check(StorageArea.Library).Allowed);

        fixture.Free = 5 * Gib + 1;
        await fixture.SampleAsync();
        fixture.Guard.Check(StorageArea.Library);
        var inside = fixture.Guard.Status(StorageArea.Library)!;

        Assert.True(inside.WritesPaused);
        Assert.Equal(StorageSpaceState.Low.ToString(), inside.State);

        fixture.Free = 5 * Gib + StorageHysteresis.Margin(5 * Gib);
        await fixture.SampleAsync();
        fixture.Guard.Check(StorageArea.Library);
        Assert.Equal(StorageSpaceState.Ample.ToString(), fixture.Guard.Status(StorageArea.Library)!.State);
    }

    [Fact]
    public async Task A_volume_pauses_below_the_floor_and_resumes_only_past_the_margin()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 20 * Gib);
        await fixture.SampleAsync();
        Assert.True(fixture.Guard.Check(StorageArea.Library).Allowed);

        // Just under the floor: paused, and the reason says it is the floor.
        fixture.Free = 5 * Gib - 1;
        await fixture.SampleAsync();
        var paused = fixture.Guard.Check(StorageArea.Library);
        Assert.False(paused.Allowed);
        Assert.Equal(StorageReasons.BelowFloor, paused.Reason);
        Assert.Equal(5 * Gib - 1, paused.FreeBytes);
        Assert.Equal(5 * Gib, paused.FloorBytes);

        // Back over the floor but inside the margin: still paused. This is the no-flapping rule.
        fixture.Free = 5 * Gib + 1;
        await fixture.SampleAsync();
        Assert.False(fixture.Guard.Check(StorageArea.Library).Allowed);

        fixture.Free = 5 * Gib + StorageHysteresis.Margin(5 * Gib) - 1;
        await fixture.SampleAsync();
        Assert.False(fixture.Guard.Check(StorageArea.Library).Allowed);

        // Past the margin: resumed, and the guard remembers when.
        fixture.Free = 5 * Gib + StorageHysteresis.Margin(5 * Gib);
        await fixture.SampleAsync();
        var resumed = fixture.Guard.Check(StorageArea.Library);
        Assert.True(resumed.Allowed);
        Assert.Equal(StorageReasons.Ok, resumed.Reason);

        var status = fixture.Guard.Status(StorageArea.Library)!;
        Assert.False(status.WritesPaused);
        Assert.NotNull(status.RecoveredAt);
        Assert.Null(status.PausedSince);
    }

    [Fact]
    public async Task A_write_that_would_take_the_volume_under_the_floor_is_refused_without_pausing_it()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 8 * Gib);
        await fixture.SampleAsync();

        var tooBig = fixture.Guard.Check(StorageArea.Staging, neededBytes: 4 * Gib);
        Assert.False(tooBig.Allowed);
        Assert.Equal(StorageReasons.WouldNotFit, tooBig.Reason);

        // Not a pause: a smaller write is allowed straight away.
        Assert.True(fixture.Guard.Check(StorageArea.Staging, neededBytes: 3 * Gib).Allowed);
        Assert.False(fixture.Guard.Status(StorageArea.Staging)!.WritesPaused);
    }

    [Fact]
    public async Task A_missing_volume_is_refused_and_an_unreadable_one_is_allowed_with_a_reason_of_its_own()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 20 * Gib);

        fixture.Probe = _ => VolumeReading.Absent;
        await fixture.SampleAsync();
        var missing = fixture.Guard.Check(StorageArea.Library);
        Assert.False(missing.Allowed);
        Assert.Equal(StorageReasons.Missing, missing.Reason);

        fixture.Probe = _ => VolumeReading.Failed;
        await fixture.SampleAsync();
        var unreadable = fixture.Guard.Check(StorageArea.Library);
        Assert.True(unreadable.Allowed);
        Assert.Equal(StorageReasons.Unreadable, unreadable.Reason);
        Assert.Null(unreadable.FreeBytes);
    }

    [Fact]
    public async Task A_reading_that_has_gone_stale_is_unreadable_not_trusted()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 1);
        await fixture.SampleAsync();
        Assert.False(fixture.Guard.Check(StorageArea.Library).Allowed);

        // Nobody measured for longer than the sampler's bound: the old "full" is not evidence any more.
        fixture.Clock.Advance(StorageSpaceSampler.StaleAfter + TimeSpan.FromSeconds(1));
        fixture.Probe = _ => throw new IOException("the mount is wedged");

        var verdict = fixture.Guard.Check(StorageArea.Library);

        Assert.True(verdict.Allowed);
        Assert.Equal(StorageReasons.Unreadable, verdict.Reason);
    }

    [Fact]
    public async Task The_floor_is_read_live_so_a_changed_setting_applies_to_the_next_answer()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 10 * Gib);
        await fixture.SampleAsync();
        Assert.True(fixture.Guard.Check(StorageArea.Library).Allowed);

        fixture.Floor = 50 * Gib;

        var verdict = fixture.Guard.Check(StorageArea.Library);
        Assert.False(verdict.Allowed);
        Assert.Equal(50 * Gib, verdict.FloorBytes);

        // The same floor draws the readiness line: Low, so Degraded.
        Assert.Equal(HealthStatus.Degraded, fixture.Sampler.Evaluate(HealthRegistration.LibraryStorage, fixture.Clock.GetUtcNow()).Status);
    }

    [Fact]
    public async Task An_area_this_composition_does_not_have_is_always_allowed()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 1);
        await fixture.SampleAsync();

        var verdict = fixture.Guard.Check(StorageArea.Prepared);

        Assert.True(verdict.Allowed);
        Assert.Equal(StorageReasons.Ok, verdict.Reason);
        Assert.Null(fixture.Guard.Status(StorageArea.Prepared));
    }

    [Fact]
    public void The_default_guard_allows_everything()
    {
        var guard = new AlwaysAllowedStorageGuard();

        foreach (var area in Enum.GetValues<StorageArea>())
        {
            Assert.True(guard.Check(area, long.MaxValue).Allowed);
        }
    }

    [Fact]
    public async Task Simulated_free_space_is_refused_unless_the_drill_switch_is_on()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: 100 * Gib, new Dictionary<string, string?>
        {
            ["Storage:SimulatedFreeBytes:Library"] = "1",
        });
        await fixture.SampleAsync();

        Assert.True(fixture.Simulation.ConfiguredButRefused);
        Assert.False(fixture.Simulation.Allowed);
        Assert.Null(fixture.Simulation.FreeBytesFor(StorageArea.Library));

        // The real volume has room, so the real answer stands.
        Assert.True(fixture.Guard.Check(StorageArea.Library).Allowed);
        Assert.False(fixture.Guard.Status(StorageArea.Library)!.Simulated);
    }

    [Fact]
    public async Task Simulated_free_space_drives_the_guard_through_a_full_drill_when_it_is_switched_on()
    {
        var file = Path.Combine(Path.GetTempPath(), $"cinomni-drill-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(file, "Library=1000\n");
            var fixture = new Fixture(floor: 5 * Gib, free: 100 * Gib, new Dictionary<string, string?>
            {
                ["Storage:AllowSimulation"] = "true",
                ["Storage:SimulationFile"] = file,
            });
            await fixture.SampleAsync();

            var low = fixture.Guard.Check(StorageArea.Library);
            Assert.False(low.Allowed);
            Assert.Equal(StorageReasons.BelowFloor, low.Reason);
            Assert.Equal(1000, low.FreeBytes);
            Assert.True(fixture.Guard.Status(StorageArea.Library)!.Simulated);

            // Another area is not touched by a line that names Library.
            Assert.True(fixture.Guard.Check(StorageArea.Staging).Allowed);

            // The drill ends by editing the file: no restart, and the next read is a second later.
            File.WriteAllText(file, "*=" + (100 * Gib));
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
            await fixture.SampleAsync();

            Assert.True(fixture.Guard.Check(StorageArea.Library).Allowed);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_first_reading_is_taken_before_anything_is_recovered_and_a_silent_mount_does_not_hold_the_start()
    {
        var fixture = new Fixture(floor: 5 * Gib, free: Gib);
        Assert.True(fixture.Guard.Check(StorageArea.Staging).Allowed); // nothing has been measured yet
        var services = new ServiceCollection()
            .AddSingleton(fixture.Sampler)
            .AddSingleton<TimeProvider>(fixture.Clock)
            .BuildServiceProvider();

        await StorageStartup.TakeFirstReadingAsync(services, NullLogger.Instance);
        Assert.Equal(StorageReasons.BelowFloor, fixture.Guard.Check(StorageArea.Staging).Reason);

        using var release = new ManualResetEventSlim();
        fixture.Probe = _ =>
        {
            release.Wait();
            return VolumeReading.Failed;
        };
        var start = StorageStartup.TakeFirstReadingAsync(services, NullLogger.Instance, TimeSpan.FromMilliseconds(50));
        await start.WaitAsync(TimeSpan.FromSeconds(10));
        release.Set();
    }

    [Fact]
    public void The_floor_setting_defaults_to_the_readiness_floor_and_reads_the_same_configuration_path()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Observability:Readiness:MinFreeDiskBytes"] = "123456" })
            .Build();

        var defaulted = StorageSettingDefinitions.Bind(new SettingsView(
            SettingsSnapshot.Empty, new ConfigurationBuilder().Build()));
        var configured = StorageSettingDefinitions.Bind(new SettingsView(SettingsSnapshot.Empty, configuration));

        Assert.Equal(5 * Gib, defaulted.MinFreeBytes);
        Assert.Equal(123456, configured.MinFreeBytes);
    }

    [SecondFilesystemFact]
    public async Task The_volume_that_is_measured_is_the_one_the_directory_is_on_not_the_filesystem_root()
    {
        // Path.GetPathRoot of any absolute Linux path is "/", so the old sampler measured the container's
        // root filesystem for every directory. Two directories on two mounts must now read differently.
        var onRoot = Directory.CreateTempSubdirectory("cinomni-volume-");
        var onShm = Directory.CreateDirectory(Path.Combine("/dev/shm", $"cinomni-volume-{Guid.NewGuid():N}"));
        try
        {
            var shm = StorageVolumes.Measure(onShm.FullName);
            Assert.Equal(VolumeState.Readable, shm.State);
            Assert.Equal(new DriveInfo("/dev/shm").TotalSize, shm.TotalBytes);

            var rootOfRootDrive = new DriveInfo("/").TotalSize;
            var temp = StorageVolumes.Measure(onRoot.FullName);
            Assert.Equal(new DriveInfo(onRoot.FullName).TotalSize, temp.TotalBytes);

            if (new DriveInfo("/dev/shm").TotalSize != rootOfRootDrive)
            {
                Assert.NotEqual(rootOfRootDrive, shm.TotalBytes);
            }

            // And through the sampler, so the report and the guard see the same numbers.
            var sampler = new StorageSpaceSampler([new StorageRoot("shm", onShm.FullName, 0)], Start);
            await sampler.RefreshAsync(Start);
            Assert.Equal(shm.TotalBytes, sampler.Snapshot("shm")!.TotalBytes);
        }
        finally
        {
            onRoot.Delete(recursive: true);
            onShm.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_missing_directory_is_missing_and_not_zero_bytes_free()
    {
        var reading = StorageVolumes.Measure(Path.Combine(Path.GetTempPath(), $"cinomni-absent-{Guid.NewGuid():N}"));

        Assert.Equal(VolumeState.Missing, reading.State);
    }

    private sealed class Fixture
    {
        public Fixture(long floor, long free, Dictionary<string, string?>? configuration = null)
        {
            Floor = floor;
            Free = free;
            Probe = _ => new VolumeReading(VolumeState.Readable, Free, 1000 * Gib);
            Clock = new ManualClock(Start);

            Sampler = new StorageSpaceSampler(
                [
                    new StorageRoot(HealthRegistration.LibraryStorage, "/library", () => Floor, StorageArea.Library),
                    new StorageRoot(HealthRegistration.StagingStorage, "/staging", () => Floor, StorageArea.Staging),
                ],
                Start,
                path => Probe(path));
            Simulation = new StorageSimulation(
                new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build(),
                Clock);
            Guard = new StorageGuard(Sampler, new LiveFloor(this), Simulation, Clock);
        }

        public long Floor { get; set; }

        public long Free { get; set; }

        public Func<string, VolumeReading> Probe { get; set; }

        public ManualClock Clock { get; }

        public StorageSpaceSampler Sampler { get; }

        public StorageSimulation Simulation { get; }

        public StorageGuard Guard { get; }

        public Task SampleAsync() => Sampler.RefreshAsync(Clock.GetUtcNow());

        private sealed class LiveFloor(Fixture owner) : ILiveOptions<StorageOptions>
        {
            public StorageOptions Current => new() { MinFreeBytes = owner.Floor };
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
