using Cinomni.Identity.Contracts;
using Cinomni.Import.Application;
using Cinomni.Import.Application.LibraryFolders;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>Checks that write to see whether they can do not write where nothing of Cinomni's belongs.</summary>
[Trait("Category", "RequiresDatabase")]
public sealed class UntouchedFolderTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_untouched_folders";
    private static readonly DateTime LongAgo = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private string _root = null!;
    private InstallationTestHost _host = null!;

    private string Library => Path.Combine(_root, "library");

    private string Films => Path.Combine(_root, "films");

    public async Task InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), $"cinomni-untouched-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Library);
        Directory.CreateDirectory(Films);
        _host = await InstallationTestHost.StartAsync(Database, root: _root);
        await using var scope = _host.Services.CreateAsyncScope();
        var folders = scope.ServiceProvider.GetRequiredService<LibraryRootService>();
        await folders.EnsureManagedAsync();
        Assert.True((await folders.AddAsync("Films", Films, autoAdopt: false)).IsSuccess);
        Directory.SetLastWriteTimeUtc(Films, LongAgo);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The first start over a database that keeps the folders and has not got every column yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_start_after_an_upgrade_leaves_the_folders_alone(bool isUpgrade)
    {
        await _host.StopAsync();
        _host = await InstallationTestHost.StartAsync(
            Database,
            configuration: new Dictionary<string, string?>
            {
                ["Import:LibraryRoot"] = Path.Combine(Films, "new library"),
                ["Downloads:Sidecar:StagingPath"] = Path.Combine(Films, "new downloads"),
            },
            root: _root,
            keepDatabase: true);
        if (isUpgrade)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<ImportDbContext>().Database;
            await database.ExecuteSqlRawAsync("ALTER TABLE import.library_roots DROP COLUMN mark_id");
        }

        Assert.Null(await StartupChecks.VerifyRuntimeContractAsync(_host.App));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Films));
    }

    /// <summary>The library was used, its disk is away, and this is the first start after the upgrade.</summary>
    [Theory]
    [InlineData("ALTER TABLE import.library_roots DROP COLUMN mark_id")]
    [InlineData("DROP TABLE import.library_files, import.library_roots CASCADE")]
    [InlineData(null)]
    public async Task The_first_start_after_an_upgrade_does_not_write_to_an_unmounted_library(string? earlier)
    {
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var root = await database.LibraryRoots.SingleAsync(folder => folder.Kind == LibraryRootKind.Managed);
            database.LibraryFiles.Add(LibraryFile.Create(root.Id, "Copper Sky (2011).mkv", LibraryFileState.Registered, DateTimeOffset.UtcNow));
            database.Jobs.Add(LandedImports.Of(Path.Combine(Library, "Copper Sky (2011).mkv"), 1_000, "hash", DateTimeOffset.UtcNow));
            await database.SaveChangesAsync();
            await database.LibraryRoots.ExecuteUpdateAsync(set => set.SetProperty(folder => folder.MarkId, (Guid?)null));
            if (earlier is not null)
            {
                await database.Database.ExecuteSqlRawAsync(earlier);
            }
        }

        Directory.Delete(Library, recursive: true);
        Directory.CreateDirectory(Library);
        Directory.SetLastWriteTimeUtc(Library, LongAgo);

        Assert.Null(await StartupChecks.VerifyRuntimeContractAsync(_host.App));

        Assert.Equal(LongAgo, Directory.GetLastWriteTimeUtc(Library));
    }

    /// <summary>The disk went away since the library was last looked at, and somebody opens the setup page.</summary>
    [Fact]
    public async Task The_setup_page_does_not_write_to_a_library_that_went_away_since_the_last_look()
    {
        await HostStartup.MigrateModulesAndRecoverAsync(_host.Services);
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IManagedLibrary>().FindProblemAsync());
        }

        var admin = (await _host.SignInAsync("operator", UserRole.Administrator)).Token;
        Directory.Move(Library, Path.Combine(_root, "unmounted"));
        Directory.CreateDirectory(Library);
        Directory.SetLastWriteTimeUtc(Library, LongAgo);

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/operations/setup", admin);
        Assert.True(response.IsSuccessStatusCode);

        Assert.Equal(LongAgo, Directory.GetLastWriteTimeUtc(Library));
    }
}
