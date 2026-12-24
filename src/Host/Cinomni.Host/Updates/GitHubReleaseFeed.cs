using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Cinomni.Kernel.Diagnostics;
using Cinomni.Kernel.Net;

namespace Cinomni.Host.Updates;

/// <summary>Why a check did not succeed. Codes, part of the contract with the console, which has the words.</summary>
internal static class ReleaseCheckFailure
{
    /// <summary>Started and not heard of again: still running, or cut short by a restart.</summary>
    public const string Unfinished = "unfinished";
    public const string Unreachable = "unreachable";
    public const string Timeout = "timeout";
    public const string RateLimited = "rate_limited";
    public const string Redirected = "redirected";
    public const string HttpStatus = "http_status";
    public const string TooLarge = "too_large";
    public const string Unreadable = "unreadable";
}

/// <summary>What asking for the releases came to.</summary>
/// <param name="NotBefore">When a rate limit asked not to be asked again, whatever else the answer said.</param>
internal abstract record FeedAnswer(DateTimeOffset? NotBefore)
{
    internal sealed record Listed(IReadOnlyList<PublishedRelease> Releases, string? ETag, DateTimeOffset? NotBefore)
        : FeedAnswer(NotBefore);

    /// <summary>The list is the one the caller already holds.</summary>
    internal sealed record Unchanged(DateTimeOffset? NotBefore) : FeedAnswer(NotBefore);

    internal sealed record Failed(string Reason, int? Status = null, DateTimeOffset? NotBefore = null)
        : FeedAnswer(NotBefore);
}

/// <summary>Where the releases come from. Its own interface so a test answers without a network.</summary>
internal interface IReleaseFeed
{
    /// <param name="etag">The tag of the list the caller holds, or null to be sent the whole list.</param>
    Task<FeedAnswer> ReadAsync(string? etag, CancellationToken cancellationToken = default);
}

/// <summary>
/// Asks GitHub for this project's published releases: one GET to one fixed address, over the Kernel's
/// SSRF-safe handler, with no redirect followed, no cookie, no ambient proxy, a bounded time that covers
/// the body too, and a body counted while it is read.
/// <para>
/// The address is a constant on purpose. A configurable one would turn "is there a new version" into a
/// request to wherever a setting points, and its answer into a link the console shows.
/// </para>
/// <para>
/// The request says nothing about the installation: the same generic <c>User-Agent</c> from every one, no
/// version, no identifier and no trace header. GitHub sees the address it came from, as any site does.
/// </para>
/// </summary>
internal sealed class GitHubReleaseFeed(
    IHttpClientFactory httpClientFactory,
    TimeProvider clock,
    ILogger<GitHubReleaseFeed> logger) : IReleaseFeed
{
    public const string ClientName = "host.release-check";

    public const string Repository = "Cinomni/cinomni";

    public const string Address = $"https://api.github.com/repos/{Repository}/releases?per_page=100";

    public const int MaxAnswerBytes = 4 * 1024 * 1024;

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private const int MaxETagLength = 200;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public static void Configure(HttpClient client)
    {
        // The feed's own deadline is the one that counts; this one stops at the response headers.
        client.Timeout = RequestTimeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Cinomni");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public static SocketsHttpHandler CreateHandler()
    {
        var handler = SsrfSafeHttpHandler.Create(ConnectTimeout, CinomniTelemetry.Modules.Operations);
        handler.UseCookies = false;
        handler.ActivityHeadersPropagator = null;
        return handler;
    }

    public async Task<FeedAnswer> ReadAsync(string? etag, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(RequestTimeout, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await RequestAsync(etag, either.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FeedAnswer.Failed(ReleaseCheckFailure.Timeout);
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException)
        {
            // Ordinary for an installation without a connection, so it is said once a day and is not an error.
            logger.LogWarning(failure, "The check for new releases could not reach GitHub.");
            return new FeedAnswer.Failed(ReleaseCheckFailure.Unreachable);
        }
    }

    private async Task<FeedAnswer> RequestAsync(string? etag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        if (etag is not null && EntityTagHeaderValue.TryParse(etag, out var known))
        {
            request.Headers.IfNoneMatch.Add(known);
        }

        var client = httpClientFactory.CreateClient(ClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        var notBefore = RateLimitOf(response);
        if (response.StatusCode == HttpStatusCode.NotModified && request.Headers.IfNoneMatch.Count > 0)
        {
            return new FeedAnswer.Unchanged(notBefore);
        }

        if (FailureOf(response, notBefore) is { } failure)
        {
            return failure;
        }

        if (await ReadBoundedAsync(response.Content, cancellationToken) is not { } body)
        {
            return new FeedAnswer.Failed(ReleaseCheckFailure.TooLarge, NotBefore: notBefore);
        }

        return ReleaseListParser.TryParse(body, out var releases)
            ? new FeedAnswer.Listed(releases, ETagOf(response), notBefore)
            : new FeedAnswer.Failed(ReleaseCheckFailure.Unreadable, NotBefore: notBefore);
    }

    private static FeedAnswer.Failed? FailureOf(HttpResponseMessage response, DateTimeOffset? notBefore)
    {
        var status = (int)response.StatusCode;
        return status switch
        {
            >= 200 and < 300 => null,
            >= 300 and < 400 => new FeedAnswer.Failed(ReleaseCheckFailure.Redirected, status, notBefore),
            429 => new FeedAnswer.Failed(ReleaseCheckFailure.RateLimited, status, notBefore),
            // GitHub also says it with a 403, which is a refusal of another kind when it names no time.
            403 when notBefore is not null => new FeedAnswer.Failed(ReleaseCheckFailure.RateLimited, status, notBefore),
            _ => new FeedAnswer.Failed(ReleaseCheckFailure.HttpStatus, status, notBefore),
        };
    }

    /// <summary>
    /// The time a rate limit names: <c>Retry-After</c>, or <c>X-RateLimit-Reset</c> once nothing remains.
    /// The later of the two, and never trusted further than the caller's own bound.
    /// </summary>
    private DateTimeOffset? RateLimitOf(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter is { } header
            ? header.Date ?? clock.GetUtcNow() + header.Delta
            : null;
        var reset = Number(response, "X-RateLimit-Remaining") == 0 && Number(response, "X-RateLimit-Reset") is { } seconds
            ? FromUnixSeconds(seconds)
            : null;

        return retryAfter > reset ? retryAfter : reset ?? retryAfter;
    }

    private static long? Number(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values)
        && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static DateTimeOffset? FromUnixSeconds(long seconds) =>
        seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    private static string? ETagOf(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() is { Length: <= MaxETagLength } etag ? etag : null;

    /// <summary>The body, or null when it is longer than <see cref="MaxAnswerBytes"/>, whatever it declared.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxAnswerBytes)
        {
            return null;
        }

        await using var body = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxAnswerBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
