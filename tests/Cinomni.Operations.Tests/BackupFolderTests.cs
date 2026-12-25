using Cinomni.Kernel.Results;
using Cinomni.Kernel.Storage;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cinomni.Operations.Tests;

/// <summary>
/// Whose files the backup folder holds, and whether it is the folder at all. The folder is a path the household
/// chose: another installation may write to it, sets may have been copied into it, and the drive it is on may be
/// absent. What a run removes or writes there rests on what the journal of this installation recorded.
/// </summary>
public sealed class BackupFolderTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_backup_folder";
    private const string NotRecognized = "backup.folder_not_recognized";
    private const int KeepCount = 2;

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private readonly string _mount = Path.Combine(Path.GetTempPath(), $"cinomni-backup-folder-{Guid.NewGuid():N}");
    private readonly WritingRunner _runner = new();
    private string _root = null!;
    private ServiceProvider _provider = null!;

    private BackupStore Store => _provider.GetRequiredService<BackupStore>();

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_mount, "cinomni", "backups");
        Directory.CreateDirectory(_root);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:KeepCount"] = $"{KeepCount}" })
            .Build();

        _provider = await OperationsTestHost.CreateAsync(
            Database,
            services =>
            {
                services.AddBackup(
                    OperationsTestHost.ConnectionStringFor(Database),
                    options =>
                    {
                        options.Root = _root;
                        options.KeepCount = KeepCount;
                    });
                services.AddBackupSchema<OperationsDbContext>(OperationsDbContext.SchemaName);
                services.AddSingleton<IDatabaseDumpRunner>(_runner);
                services.AddSingleton<IStorageGuard, RoomyGuard>();
            },
            configuration: configuration);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();

        try
        {
            Directory.Delete(_mount, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must never fail a test run.
        }
    }

    [Fact]
    public async Task Retention_counts_and_removes_only_the_sets_this_installation_recorded()
    {
        var own = new[] { await PutOwnSetAsync(1), await PutOwnSetAsync(2), await PutOwnSetAsync(3) };
        var foreign = Enumerable.Range(0, 7).Select(days => PutSet(Now.AddDays(-days).AddHours(-5))).ToArray();

        var made = await SucceedAsync();

        // Its own two newest, whatever else is there, and every set of the other installation.
        Assert.Equal(
            new[] { made, own[0] }.Concat(foreign).Order(StringComparer.Ordinal),
            Store.List().Select(set => set.Stamp).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_set_with_a_recorded_name_and_another_content_is_somebody_elses()
    {
        var kept = await PutOwnSetAsync(1);

        // Two installations on one machine start together and take their first backup in the same second. This one
        // took its own in another folder; the one that is here now is not it.
        var sameSecond = await PutOwnSetAsync(3);
        PutSet(Now.AddDays(-3), "the other installation's dump");

        await SucceedAsync();

        Assert.NotNull(Store.Find(sameSecond));
        Assert.NotNull(Store.Find(kept));
    }

    [Fact]
    public async Task A_restored_database_rotates_the_sets_it_remembers_and_leaves_the_later_ones()
    {
        var remembered = new[] { await PutOwnSetAsync(6), await PutOwnSetAsync(7) };

        // The dump was taken while its own run was open, so the restored journal has that run and not how it ended.
        var restoredFrom = PutSet(Now.AddDays(-5));
        await RecordAsync(Now.AddDays(-5), BackupRunOutcome.Running);
        var later = new[] { PutSet(Now.AddDays(-4)), PutSet(Now.AddDays(-3)) };

        var made = await SucceedAsync();

        Assert.Equal(
            new[] { made, remembered[0], restoredFrom }.Concat(later).Order(StringComparer.Ordinal),
            Store.List().Select(set => set.Stamp).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_unfinished_dump_of_another_installation_stays_until_nothing_can_be_writing_it()
    {
        var recent = PutPartial(Now.AddDays(-2), age: TimeSpan.FromDays(2));
        var abandoned = PutPartial(Now.AddDays(-9), age: TimeSpan.FromDays(9));
        var own = PutPartial(Now.AddDays(-3), age: TimeSpan.FromDays(3));
        await RecordAsync(Now.AddDays(-3), BackupRunOutcome.Failed);

        await SucceedAsync();

        Assert.True(File.Exists(recent));
        Assert.False(File.Exists(abandoned));
        Assert.False(File.Exists(own));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(BackupRunOutcome.Interrupted, true)]
    [InlineData(BackupRunOutcome.Failed, false)]
    public async Task A_dump_without_its_manifest_goes_only_when_this_installation_recorded_that_its_run_failed(
        string? recorded, bool stays)
    {
        // Copied in without its manifest, or whole when the database this one was restored from was dumped: a dump
        // is readable without a manifest, so only a run that is known to have failed makes it a leftover.
        var at = Now.AddDays(-30);
        var dump = Store.DumpPathFor(BackupStore.StampFor(at));
        File.WriteAllText(dump, "a dump");
        Age(dump, TimeSpan.FromDays(30));
        if (recorded is not null)
        {
            await RecordAsync(at, recorded);
        }

        await SucceedAsync();

        Assert.Equal(stays, File.Exists(dump));
    }

    [Fact]
    public async Task A_dump_another_installation_is_writing_is_never_written_over()
    {
        var beingWritten = Enumerable.Range(0, 10)
            .Select(seconds => PutPartial(DateTimeOffset.UtcNow.AddSeconds(seconds), age: TimeSpan.Zero))
            .ToArray();

        var outcome = await RunAsync();

        Assert.True(outcome.IsFailure);
        Assert.Equal(BackupService.WriteFailedCode, outcome.Error.Code);
        Assert.All(beingWritten, path => Assert.Equal("half a dump", File.ReadAllText(path)));
    }

    [Fact]
    public async Task A_missing_folder_that_should_hold_backups_is_not_made_on_the_disk_below_it()
    {
        await PutOwnSetAsync(1);
        var drive = Path.Combine(_mount, "cinomni");
        var away = _mount + "-away";
        Directory.Move(drive, away);

        var outcome = await RunAsync();

        Assert.True(outcome.IsFailure);
        Assert.Equal(NotRecognized, outcome.Error.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_mount));
        Assert.Equal(0, _runner.DumpCount);

        // Kept where every other failure is, and tried again like one.
        var failed = (await ReadRunsAsync())[^1];
        Assert.Equal(BackupRunOutcome.Failed, failed.Outcome);
        Assert.StartsWith($"[{NotRecognized}]", failed.Reason, StringComparison.Ordinal);

        // The drive is back: nothing else has to be done.
        Directory.Move(away, drive);
        await SucceedAsync();
        Assert.Equal(2, Store.List().Count);
    }

    [Fact]
    public async Task An_empty_folder_that_should_hold_backups_is_an_empty_mount_point()
    {
        // The packaged installation: the folder is itself the mount, so without its drive it is there and empty.
        var stamp = await PutOwnSetAsync(1);
        File.Delete(Store.DumpPathFor(stamp));
        File.Delete(Store.ManifestPathFor(stamp));

        var outcome = await RunAsync();

        Assert.True(outcome.IsFailure);
        Assert.Equal(NotRecognized, outcome.Error.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task A_folder_with_only_the_sets_of_another_installation_is_not_the_one_it_knows()
    {
        await RecordAsync(Now.AddDays(-1), BackupRunOutcome.Succeeded, "a dump in another folder");
        var foreign = PutSet(Now.AddDays(-2));

        var outcome = await RunAsync();

        Assert.True(outcome.IsFailure);
        Assert.Equal(NotRecognized, outcome.Error.Code);
        Assert.Equal(foreign, Assert.Single(Store.List()).Stamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_installation_that_never_took_a_backup_makes_its_folder_without_asking(bool afterFailures)
    {
        Directory.Delete(_root);
        if (afterFailures)
        {
            await RecordAsync(Now.AddHours(-1), BackupRunOutcome.Failed);
        }

        var made = await SucceedAsync();

        Assert.Equal(made, Assert.Single(Store.List()).Stamp);
    }

    [Fact]
    public async Task A_folder_that_holds_only_the_set_the_database_was_restored_from_is_recognized()
    {
        // Retention removed the sets the restored journal knows, or only this one was copied to the new machine.
        await RecordAsync(Now.AddDays(-2), BackupRunOutcome.Succeeded, "removed since");
        PutSet(Now.AddDays(-1));
        await RecordAsync(Now.AddDays(-1), BackupRunOutcome.Running);

        await SucceedAsync();

        Assert.Equal(2, Store.List().Count);
    }

    private async Task<Result<BackupManifest>> RunAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BackupService>().CreateAsync(BackupTrigger.Scheduled);
    }

    /// <summary>A run that has to work, and the name of the set it made.</summary>
    private async Task<string> SucceedAsync()
    {
        var outcome = await RunAsync();
        Assert.True(outcome.IsSuccess, outcome.IsFailure ? outcome.Error.Message : null);
        return BackupStore.StampFor(outcome.Value.CreatedAt);
    }

    private async Task<List<BackupRun>> ReadRunsAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OperationsDbContext>()
            .BackupRuns.AsNoTracking().OrderBy(run => run.StartedAt).ToListAsync();
    }

    /// <summary>A complete set as this installation leaves one: the files, and the row of the run that made them.</summary>
    private async Task<string> PutOwnSetAsync(int daysAgo)
    {
        var at = Now.AddDays(-daysAgo);
        var stamp = PutSet(at, $"own {daysAgo}");
        await RecordAsync(at, BackupRunOutcome.Succeeded, $"own {daysAgo}");
        return stamp;
    }

    /// <summary>A complete set and nothing in the journal: another installation's, or one that was copied in.</summary>
    private string PutSet(DateTimeOffset at, string content = "a dump")
    {
        var stamp = BackupStore.StampFor(at);
        File.WriteAllText(Store.DumpPathFor(stamp), content);
        var manifest = new BackupManifest
        {
            CreatedAt = at,
            DumpFileName = Path.GetFileName(Store.DumpPathFor(stamp)),
            DumpSizeBytes = content.Length,
            DumpSha256 = HashOf(content),
        };
        File.WriteAllText(Store.ManifestPathFor(stamp), manifest.ToJson());
        return stamp;
    }

    private string PutPartial(DateTimeOffset at, TimeSpan age)
    {
        var path = Store.PartialPathFor(BackupStore.StampFor(at));
        File.WriteAllText(path, "half a dump");
        Age(path, age);
        return path;
    }

    private async Task RecordAsync(DateTimeOffset at, string outcome, string? content = null)
    {
        await using var scope = _provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        dbContext.BackupRuns.Add(new BackupRun
        {
            Id = Guid.CreateVersion7(at),
            TriggeredBy = BackupTrigger.Scheduled,
            Outcome = outcome,
            StartedAt = at,
            CompletedAt = outcome == BackupRunOutcome.Running ? null : at,
            Stamp = content is null ? null : BackupStore.StampFor(at),
            DumpSizeBytes = content?.Length,
            DumpSha256 = content is null ? null : HashOf(content),
        });
        await dbContext.SaveChangesAsync();
    }

    private static string HashOf(string content) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));

    private static void Age(string path, TimeSpan by) => File.SetLastWriteTimeUtc(path, (Now - by).UtcDateTime);

    private sealed class RoomyGuard : IStorageGuard
    {
        public StorageVerdict Check(StorageArea area, long neededBytes = 0) => new(true, StorageReasons.Ok, null, 0);
    }

    private sealed class WritingRunner : IDatabaseDumpRunner
    {
        public int DumpCount { get; private set; }

        public async Task<Result> DumpAsync(string targetFile, CancellationToken cancellationToken = default)
        {
            DumpCount++;
            await File.WriteAllTextAsync(targetFile, $"fake dump {Guid.NewGuid():N}", cancellationToken);
            return Result.Success();
        }

        public Task<Result> RestoreAsync(string sourceFile, string databaseName, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success());

        public Task<Result<string>> ProbeVersionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<string>.Success("pg_dump (PostgreSQL) 16.0 (fake)"));
    }
}
