using System.Globalization;
using System.Text;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Downloads.Usenet;
using Cinomni.Kernel.Identifiers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Cinomni.Downloads.Tests.YencWire;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// A packed release end to end with nothing scripted but the NNTP server: a four-volume RAR 5 archive
/// and the par2 set par2 made for it, posted as articles, one of which the server never had. The
/// download fetches the archive and the par2 index, par2 says what is short, the recovery volumes that
/// cover it are fetched, par2 rebuilds the volume, unar extracts the film, and Import is left the film
/// and the NZB.
/// </summary>
[Collection(UsenetDownloadServiceTests.Ticks)]
public sealed class UsenetRealToolsFlowTests : IAsyncLifetime
{
    private const int ArticleBytes = 3000;

    private readonly DirectoryInfo _staging = Directory.CreateTempSubdirectory("cinomni-usenet-real-");
    private readonly DirectoryInfo _poster = Directory.CreateTempSubdirectory("cinomni-usenet-poster-");
    private readonly FakeNntpServer _server = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync() =>
        _provider = await DownloadsTestHost.CreateAsync(
            "cinomni_test_usenetrealtools",
            new FakeTorrentEngine(),
            services =>
            {
                services.AddSingleton(new SidecarOptions { StagingPath = _staging.FullName.Replace('\\', '/') });
                services.AddSingleton(_server.Options);
            });

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _server.DisposeAsync();
        _staging.Delete(recursive: true);
        _poster.Delete(recursive: true);
    }

    [UsenetToolsFact]
    public async Task A_packed_release_with_a_hole_is_repaired_and_unpacked_by_the_real_programs()
    {
        string[] volumes = ["Film.part1.rar", "Film.part2.rar", "Film.part3.rar", "Film.part4.rar"];
        UsenetToolsIntegrationTests.CopyFixtures(_poster.FullName, volumes);
        await UsenetToolsIntegrationTests.CreateParityAsync(_poster.FullName, volumes);
        var posted = Directory.GetFiles(_poster.FullName).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        var recovery = posted.Where(name => NzbPolicy.Role(name!) == NzbFileRole.ParityRecovery).ToList();
        Assert.NotEmpty(recovery);

        // The third article of the second volume never reached the server.
        var download = await ArrangeAsync(posted!, missing: "Film.part2.rar#3");

        var task = await SettleAsync(download);

        Assert.True(task.State == DownloadState.Completed, task.LastError);
        Assert.Equal(UsenetToolsIntegrationTests.FilmSha256, UsenetToolsIntegrationTests.Sha256(Path.Combine(download.Folder, "Film.mkv")));
        Assert.Equal(["Film.mkv", "release.nzb"], Directory.GetFileSystemEntries(download.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains(task.History, entry => entry.Trigger == "FetchRecovery");
        Assert.StartsWith("par2 rebuilt ", task.History.Single(entry => entry.Trigger == "Repaired").Note, StringComparison.Ordinal);
        Assert.Equal("Unpacked 1 video file (49152 bytes) from 1 archive.", task.History.Single(entry => entry.Trigger == "Unpacked").Note);
        // Only the recovery a repair needed was fetched: at least one volume was never asked for.
        Assert.Contains(recovery, volume => !_server.Requested.Any(id => id.StartsWith(volume + "#", StringComparison.Ordinal)));
    }

    private sealed record Arranged(Guid AttemptId, string Folder);

    /// <summary>Posts every file as articles of <see cref="ArticleBytes"/>, ids <c>name#n</c>, and writes the NZB.</summary>
    private async Task<Arranged> ArrangeAsync(IReadOnlyList<string> files, string missing)
    {
        var nzb = new StringBuilder("<nzb>");
        foreach (var name in files)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(_poster.FullName, name));
            var parts = bytes.Chunk(ArticleBytes).ToList();
            nzb.Append(CultureInfo.InvariantCulture, $"<file subject=\"&quot;{name}&quot; yEnc (1/{parts.Count})\"><segments>");
            for (var i = 0; i < parts.Count; i++)
            {
                var id = $"{name}#{i + 1}";
                nzb.Append(CultureInfo.InvariantCulture, $"<segment bytes=\"{parts[i].Length}\" number=\"{i + 1}\">{id}</segment>");
                if (id != missing)
                {
                    _server.Add(id, SignedArticle(parts[i]));
                }
            }

            nzb.Append("</segments></file>");
        }

        var attemptId = Uuid7.New();
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().AddDownloadAsync(
                attemptId: attemptId,
                intentId: Uuid7.New(),
                workId: Uuid7.New(),
                targetId: Uuid7.New(),
                releaseGuid: "n1",
                downloadUrl: "https://indexer.example/nzb/n1",
                protocol: DownloadProtocols.Usenet);
        }

        var folder = Path.Combine(_staging.FullName, attemptId.ToString());
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "release.nzb"), nzb.Append("</nzb>").ToString());
        return new Arranged(attemptId, folder);
    }

    private async Task<DownloadTask> SettleAsync(Arranged download)
    {
        for (var step = 0; step < 40; step++)
        {
            await using (var scope = _provider.CreateAsyncScope())
            {
                var task = await scope.ServiceProvider.GetRequiredService<DownloadsDbContext>().Tasks
                    .AsNoTracking()
                    .Include(t => t.History)
                    .SingleAsync(t => t.AttemptId == download.AttemptId);
                if (task.State is DownloadState.Completed or DownloadState.Error)
                {
                    return task;
                }
            }

            await using (var scope = _provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<UsenetDownloadService>().AdvanceAsync(CancellationToken.None);
            }

            await using (var scope = _provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<UsenetPostProcessor>().ProcessNextAsync(CancellationToken.None);
            }
        }

        throw new InvalidOperationException("The download did not settle.");
    }
}
