using System.Globalization;
using Cinomni.Discovery.Contracts;
using Cinomni.Downloads.Contracts;
using Cinomni.Downloads.Engine;
using Cinomni.Downloads.Persistence;
using Cinomni.Kernel.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// Fetches one Usenet download a short way, then returns. The torrent engine is never asked. With no
/// server set, it fails before the NZB is fetched; a release this server cannot finish (a packed one
/// with no unpacking program) is refused before any article is fetched. Progress is the parts already
/// on disk, so a tick that is run again does not fetch them twice.
/// <para>
/// What is fetched: the video files, the archive volumes and the par2 file that verifies them. The
/// recovery volumes, usually most of the par2 data, are fetched only once a verification has said
/// blocks are missing, and only as many as it needs. An article the server does not have is a hole
/// par2 can fill; it fails the download at once only when the release carries no par2 to fill it with.
/// A server that cannot be reached is waited out for <see cref="OutageGrace"/>, then the download fails.
/// </para>
/// <para>
/// A plain video with nothing to verify or unpack is completed here. Anything else is handed to
/// <see cref="UsenetPostProcessor"/>, which runs outside the command queue.
/// </para>
/// </summary>
public sealed class UsenetDownloadService(
    DownloadsDbContext dbContext,
    UsenetTaskStore store,
    UsenetOptions options,
    IUsenetTools tools,
    IHttpClientFactory httpClientFactory,
    ILogger<UsenetDownloadService> logger,
    IReleaseFileSource? releaseFiles = null)
{
    public const string Protocol = "Usenet";
    public const string NoServer = "No Usenet server is configured.";
    public const string ClientName = "usenet-nzb";
    public const string ArticleRefused = "The Usenet server could not supply an article.";

    public const string MissingWithoutParity =
        "The Usenet server does not have part of this release, and the release carries no par2 data to rebuild it.";

    internal const string OutageMarker = UsenetWorkspace.OutageMarker;

    /// <summary>
    /// The ids of the parts stored so far, one to a line, added as each part lands. Rewriting the whole
    /// record per part would cost writes that grow with the square of the release, and a release of
    /// 10 GB is thousands of parts. A line is also what lets a record cut short be told from a whole one.
    /// </summary>
    internal const string ProgressFile = UsenetWorkspace.ProgressFile;

    private static readonly TimeSpan TickBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OutageGrace = TimeSpan.FromMinutes(15);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task AdvanceAsync(CancellationToken cancellationToken)
    {
        if (!await Gate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            var id = await dbContext.Tasks
                .AsNoTracking()
                .Where(t => t.Protocol == Protocol
                    && (t.State == DownloadState.Queued || t.State == DownloadState.Downloading)
                    && (t.UsenetPhase == null || t.UsenetPhase == UsenetPhase.Fetching))
                .OrderBy(t => t.CreatedAt)
                .Select(t => t.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (id == Guid.Empty)
            {
                return;
            }

            await AdvanceOneAsync(id, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task AdvanceOneAsync(Guid id, CancellationToken cancellationToken)
    {
        var task = await store.LoadAsync(id, cancellationToken);
        if (task is null || task.Protocol != Protocol
            || task.State is not (DownloadState.Queued or DownloadState.Downloading)
            || task.UsenetPhase is not (null or UsenetPhase.Fetching))
        {
            return;
        }

        // Before anything below changes the task: what the history gained is what this tick adds to it.
        var historyBefore = task.History.Count;

        // Before the NZB is fetched: an indexer may count every NZB taken against a daily limit, and
        // without a server nothing fetched here could be used.
        if (!options.IsConfigured)
        {
            await store.FailAsync(task, historyBefore, NoServer, cancellationToken);
            return;
        }

        Directory.CreateDirectory(task.SavePath);
        NzbDocument document;
        try
        {
            document = NzbDocumentParser.Parse(await ReadNzbAsync(task, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A Usenet release could not be read.");
            await store.FailAsync(task, historyBefore, "The NZB could not be read.", cancellationToken);
            return;
        }

        var available = await tools.DetectAsync(cancellationToken);
        var release = UsenetRelease.From(document);
        if (release.Refusal(options, available) is { } refusal)
        {
            await store.FailAsync(task, historyBefore, refusal, cancellationToken);
            return;
        }

        var (_, chosen) = UsenetWorkspace.ReadRecovery(task.SavePath);
        var wanted = release.FetchSet(available, chosen);
        var done = UsenetWorkspace.ReadLines(task.SavePath, UsenetWorkspace.ProgressFile);
        var missing = UsenetWorkspace.ReadLines(task.SavePath, UsenetWorkspace.MissingFile);
        var pending = wanted
            .SelectMany(file => file.Segments.Select(segment => (file, segment)))
            .Where(item => !done.Contains(item.segment.MessageId) && !missing.Contains(item.segment.MessageId))
            .ToList();
        if (pending.Count == 0)
        {
            await FinishFetchingAsync(task, release, available, historyBefore, [], cancellationToken);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var events = new List<IDomainEvent>();
        if (task.MarkDownloading(now))
        {
            events.AddRange(UsenetTaskStore.Claims(task, c => new DownloadStarted(task.Id, c.IntentId, c.AttemptId, string.Empty)));
        }

        var stored = 0;
        NntpUnavailableException? outage = null;
        try
        {
            await using var client = await NntpClient.ConnectAsync(options, cancellationToken);
            var deadline = DateTimeOffset.UtcNow + TickBudget;
            foreach (var (file, segment) in pending)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }

                try
                {
                    var article = await client.ArticleAsync(segment.MessageId, cancellationToken);
                    var decoded = Yenc.Decode(article);
                    await File.WriteAllBytesAsync(UsenetWorkspace.PartPath(task.SavePath, file.Name, segment.Number), decoded, cancellationToken);
                    done.Add(segment.MessageId);
                    await UsenetWorkspace.AppendLineAsync(task.SavePath, UsenetWorkspace.ProgressFile, segment.MessageId, cancellationToken);
                }
                catch (NntpArticleMissingException) when (release.CanRepair(available))
                {
                    // A hole par2 may fill. Recorded, so the article is not asked for again; whether the
                    // release carries enough recovery data is for the verification to say.
                    missing.Add(segment.MessageId);
                    await UsenetWorkspace.AppendLineAsync(task.SavePath, UsenetWorkspace.MissingFile, segment.MessageId, cancellationToken);
                }

                stored++;
            }
        }
        catch (NntpArticleMissingException)
        {
            await store.FailAsync(task, historyBefore, MissingWithoutParity, cancellationToken);
            return;
        }
        catch (NntpUnavailableException ex)
        {
            // The server's bad minute, not an answer about this release. The next tick starts again from
            // the parts on disk.
            outage = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A Usenet article could not be fetched.");
            await store.FailAsync(task, historyBefore, ArticleRefused, cancellationToken);
            return;
        }

        if (stored > 0)
        {
            ClearOutage(task.SavePath);
        }

        if (outage is not null)
        {
            if (stored == 0 && OutageOutlastedGrace(task.SavePath, DateTimeOffset.UtcNow))
            {
                logger.LogWarning(outage, "The Usenet server has not answered for {Grace}.", OutageGrace);
                await store.FailAsync(task, historyBefore, "The Usenet server did not answer for too long.", cancellationToken);
                return;
            }

            logger.LogWarning("The Usenet server could not be reached ({Reason}); the download will try again.", outage.Message);
        }

        if (wanted.All(file => file.Segments.All(segment => done.Contains(segment.MessageId) || missing.Contains(segment.MessageId))))
        {
            await FinishFetchingAsync(task, release, available, historyBefore, events, cancellationToken);
            return;
        }

        await store.PersistAsync(task, historyBefore, events, cancellationToken);
    }

    /// <summary>
    /// Every wanted article is on disk or known to be missing. A release with something to verify, repair,
    /// join or unpack goes to the worker that does it; a plain video is completed here, as it always was.
    /// </summary>
    private async Task FinishFetchingAsync(
        DownloadTask task,
        UsenetRelease release,
        UsenetToolAvailability available,
        int historyBefore,
        List<IDomainEvent> events,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (task.MarkDownloading(now))
        {
            events.AddRange(UsenetTaskStore.Claims(task, c => new DownloadStarted(task.Id, c.IntentId, c.AttemptId, string.Empty)));
        }

        if (release.NeedsFinishing(available))
        {
            var holes = UsenetWorkspace.ReadLines(task.SavePath, UsenetWorkspace.MissingFile).Count;
            var next = release.CanRepair(available) ? UsenetPhase.Verifying : UsenetPhase.Unpacking;
            var note = holes == 0
                ? "Every article arrived."
                : string.Create(CultureInfo.InvariantCulture, $"{holes} {(holes == 1 ? "article was" : "articles were")} not on the server; par2 is to rebuild them.");
            task.EnterUsenetPhase(next, next == UsenetPhase.Verifying ? "Verify" : "Unpack", note, now);
            await store.PersistAsync(task, historyBefore, events, cancellationToken);
            return;
        }

        var videos = new List<(string RelativePath, long Size)>();
        foreach (var (file, _) in release.Files.Where(f => f.Role == NzbFileRole.Video))
        {
            await UsenetWorkspace.AssembleAsync(task.SavePath, file, cancellationToken);
            var info = new FileInfo(Path.Combine(task.SavePath, file.Name));
            if (info.Exists)
            {
                videos.Add((file.Name, info.Length));
            }
        }

        var completed = await store.CompleteAsync(task, historyBefore, videos, cancellationToken, events);
        if (completed)
        {
            // Only once the row says it is done: until then a tick that is run again assembles the file
            // from these parts.
            store.Discard(task.SavePath, videos.Select(video => video.RelativePath).Append(UsenetWorkspace.NzbFile).ToHashSet(StringComparer.Ordinal));
        }
    }

    private async Task<string> ReadNzbAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        var path = Path.Combine(task.SavePath, UsenetWorkspace.NzbFile);
        if (File.Exists(path))
        {
            return await File.ReadAllTextAsync(path, cancellationToken);
        }

        byte[] bytes;
        if (releaseFiles is not null)
        {
            var fetched = await releaseFiles.FetchAsync(task.DownloadUrl, cancellationToken);
            if (fetched.Outcome == ReleaseFileOutcome.TorrentFile && fetched.TorrentFile is { Length: > 0 } file)
            {
                bytes = file;
            }
            else
            {
                bytes = await FetchAnonymousAsync(task.DownloadUrl, cancellationToken);
            }
        }
        else
        {
            bytes = await FetchAnonymousAsync(task.DownloadUrl, cancellationToken);
        }

        await File.WriteAllBytesAsync(path, bytes, cancellationToken);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> FetchAnonymousAsync(string url, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ClientName);
        var fetched = await TorrentLinkFetch.FetchAsync(http, url, logger, cancellationToken);
        return fetched.File ?? throw new InvalidOperationException("The NZB link did not return a file.");
    }

    /// <summary>
    /// A server that answers nothing is waited out, but not for ever: the first tick that stored no
    /// article writes the time down, and one that finds it older than <see cref="OutageGrace"/> says so.
    /// Failing frees the acquisition to look for another release.
    /// </summary>
    private static bool OutageOutlastedGrace(string savePath, DateTimeOffset now)
    {
        var path = Path.Combine(savePath, OutageMarker);
        if (File.Exists(path)
            && DateTimeOffset.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
        {
            return now - since > OutageGrace;
        }

        File.WriteAllText(path, now.ToString("O", CultureInfo.InvariantCulture));
        return false;
    }

    private static void ClearOutage(string savePath) => File.Delete(Path.Combine(savePath, OutageMarker));
}
