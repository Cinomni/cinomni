using System.Net;
using System.Net.Http.Headers;
using Cinomni.Host.SystemInfo;
using Cinomni.Host.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Host.Tests;

/// <summary>
/// The one request the check for new releases makes: where it goes, what it says about the installation
/// (nothing), and what every kind of answer is taken for.
/// </summary>
public sealed class GitHubReleaseFeedTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private readonly ScriptedGitHub _github = new();
    private readonly TimerClock _clock = new(Now);
    private readonly ServiceProvider _services;

    public GitHubReleaseFeedTests()
    {
        var services = new ServiceCollection();
        services
            .AddHttpClient(GitHubReleaseFeed.ClientName, GitHubReleaseFeed.Configure)
            .ConfigurePrimaryHttpMessageHandler(() => _github);
        _services = services.BuildServiceProvider();
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task It_asks_the_official_repository_and_says_nothing_about_the_installation()
    {
        await Feed().ReadAsync(etag: null);

        var request = Assert.Single(_github.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.github.com/repos/Cinomni/cinomni/releases?per_page=100", request.Uri?.AbsoluteUri);
        Assert.False(request.HasBody);

        // The whole of what is sent. A header nobody meant to send would show up here.
        Assert.Equal(["Accept", "User-Agent", "X-GitHub-Api-Version"], request.Headers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Cinomni", request.Headers["User-Agent"]);
        Assert.DoesNotContain(
            request.Headers.Values,
            value => value.Contains(BuildInfo.Current.Version, StringComparison.Ordinal));
    }

    [Fact]
    public void The_transport_follows_no_redirect_and_adds_no_cookie_proxy_or_trace_header()
    {
        using var handler = GitHubReleaseFeed.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.ActivityHeadersPropagator);
        // The Kernel's guard: it resolves the name itself and refuses an address that is not public.
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public void The_installation_registers_its_client_on_that_transport()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReleaseCheck();
        using var provider = services.BuildServiceProvider();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(GitHubReleaseFeed.ClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        Assert.NotNull(transport.ConnectCallback);
    }

    [Fact]
    public async Task A_known_list_is_asked_for_conditionally_and_an_unchanged_one_is_not_downloaded()
    {
        _github.AnswerWith(() =>
        {
            var response = ScriptedGitHub.Releases(ScriptedGitHub.Release("0.1.0-alpha.5"));
            response.Headers.ETag = new EntityTagHeaderValue("\"abc\"", isWeak: true);
            return response;
        });
        var listed = Assert.IsType<FeedAnswer.Listed>(await Feed().ReadAsync(etag: null));
        Assert.Equal("W/\"abc\"", listed.ETag);

        _github.AnswerWith(() => new HttpResponseMessage(HttpStatusCode.NotModified));
        var second = await Feed().ReadAsync(listed.ETag);

        Assert.IsType<FeedAnswer.Unchanged>(second);
        Assert.Equal("W/\"abc\"", _github.Requests[1].Headers["If-None-Match"]);
    }

    [Fact]
    public async Task Not_modified_without_a_list_to_compare_with_is_not_a_success()
    {
        _github.AnswerWith(() => new HttpResponseMessage(HttpStatusCode.NotModified));

        Assert.IsType<FeedAnswer.Failed>(await Feed().ReadAsync(etag: null));
    }

    [Theory]
    [InlineData(301, "https://api.github.com/repositories/1/releases")]
    [InlineData(302, "https://elsewhere.example.test/releases")]
    [InlineData(307, "http://169.254.169.254/latest/meta-data")]
    public async Task A_redirect_is_refused_wherever_it_points(int status, string location)
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(status, ("Location", location)));

        var failed = await FailAsync();

        Assert.Equal(ReleaseCheckFailure.Redirected, failed.Reason);
        Assert.Equal(status, failed.Status);
        Assert.Equal("api.github.com", Assert.Single(_github.Requests).Uri?.Host);
    }

    [Fact]
    public async Task Too_many_requests_waits_as_long_as_it_was_told_to()
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(429, ("Retry-After", "1800")));

        var failed = await FailAsync();

        Assert.Equal((ReleaseCheckFailure.RateLimited, 429), (failed.Reason, failed.Status));
        Assert.Equal(Now.AddMinutes(30), failed.NotBefore);
    }

    [Fact]
    public async Task A_403_with_nothing_remaining_is_a_rate_limit_until_its_reset()
    {
        var reset = Now.AddMinutes(42);
        _github.AnswerWith(() => ScriptedGitHub.Status(
            403, ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString())));

        var failed = await FailAsync();

        Assert.Equal(ReleaseCheckFailure.RateLimited, failed.Reason);
        Assert.Equal(reset, failed.NotBefore);
    }

    [Fact]
    public async Task The_later_of_the_two_waits_counts()
    {
        var reset = Now.AddMinutes(10).ToUnixTimeSeconds().ToString();
        _github.AnswerWith(() => ScriptedGitHub.Status(
            403, ("Retry-After", "3600"), ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", reset)));

        Assert.Equal(Now.AddHours(1), (await FailAsync()).NotBefore);
    }

    [Fact]
    public async Task A_403_that_names_no_wait_is_a_plain_refusal()
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(
            403, ("X-RateLimit-Remaining", "55"), ("X-RateLimit-Reset", Now.AddMinutes(42).ToUnixTimeSeconds().ToString())));

        var failed = await FailAsync();

        Assert.Equal((ReleaseCheckFailure.HttpStatus, 403), (failed.Reason, failed.Status));
        Assert.Null(failed.NotBefore);
    }

    [Theory]
    [InlineData("Retry-After", "soon")]
    [InlineData("Retry-After", "-5")]
    [InlineData("X-RateLimit-Reset", "99999999999999999999999")]
    [InlineData("X-RateLimit-Reset", "9223372036854775807")]
    public async Task A_wait_nobody_can_read_is_ignored(string header, string value)
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(429, ("X-RateLimit-Remaining", "0"), (header, value)));

        var failed = await FailAsync();

        Assert.Equal(ReleaseCheckFailure.RateLimited, failed.Reason);
        Assert.Null(failed.NotBefore);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Any_other_status_is_a_failure_with_its_number_and_nothing_of_the_body(int status)
    {
        _github.AnswerWith(() => ScriptedGitHub.Status(status));

        var failed = await FailAsync();

        Assert.Equal((ReleaseCheckFailure.HttpStatus, status), (failed.Reason, failed.Status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_beyond_the_limit_is_dropped_whether_or_not_it_admits_its_length(bool declaresLength)
    {
        var endless = new CountingStream(declaresLength ? GitHubReleaseFeed.MaxAnswerBytes + 1 : null);
        _github.AnswerWith(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endless) });

        var failed = await FailAsync();

        Assert.Equal(ReleaseCheckFailure.TooLarge, failed.Reason);
        Assert.InRange(endless.BytesRead, 0, GitHubReleaseFeed.MaxAnswerBytes + (1024 * 1024));
    }

    [Fact]
    public async Task An_answer_that_is_not_a_list_is_unreadable()
    {
        _github.AnswerWith(() => ScriptedGitHub.Json("<html>Sign in to the network</html>"));

        Assert.Equal(ReleaseCheckFailure.Unreadable, (await FailAsync()).Reason);
    }

    [Fact]
    public async Task No_connection_is_a_failure_and_not_an_exception()
    {
        _github.Answer = (_, _) => throw new HttpRequestException("No such host is known.");

        Assert.Equal(ReleaseCheckFailure.Unreachable, (await FailAsync()).Reason);
    }

    [Fact]
    public async Task A_body_that_stops_arriving_ends_at_the_deadline()
    {
        // The client's own timeout ends with the headers; this is the case it does not cover.
        var silent = new SilentStream();
        _github.AnswerWith(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(silent) });

        var reading = Feed().ReadAsync(etag: null);
        await silent.IsBeingRead.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(reading.IsCompleted);
        _clock.Expire();

        var failed = Assert.IsType<FeedAnswer.Failed>(await reading.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(ReleaseCheckFailure.Timeout, failed.Reason);
        Assert.Equal(GitHubReleaseFeed.RequestTimeout, _clock.DueTime);
    }

    [Fact]
    public async Task The_caller_leaving_is_not_a_failure_to_record()
    {
        using var leaving = new CancellationTokenSource();
        _github.Answer = async (_, cancellationToken) =>
        {
            await leaving.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return ScriptedGitHub.Releases();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Feed().ReadAsync(etag: null, leaving.Token));
    }

    private GitHubReleaseFeed Feed() => new(
        _services.GetRequiredService<IHttpClientFactory>(), _clock, NullLogger<GitHubReleaseFeed>.Instance);

    private async Task<FeedAnswer.Failed> FailAsync() =>
        Assert.IsType<FeedAnswer.Failed>(await Feed().ReadAsync(etag: null));

    /// <summary>A clock whose timers fire when the test says so.</summary>
    private sealed class TimerClock(DateTimeOffset now) : TimeProvider
    {
        private Action? _fire;

        public TimeSpan DueTime { get; private set; }

        public override DateTimeOffset GetUtcNow() => now;

        public void Expire() => _fire?.Invoke();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DueTime = dueTime;
            _fire = () => callback(state);
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>A body with no end, which counts how much of it anybody was willing to read.</summary>
    private sealed class CountingStream(long? declared) : UnseekableStream
    {
        public long BytesRead { get; private set; }

        public override bool CanSeek => declared is not null;

        public override long Length => declared ?? throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer.Span.Fill((byte)' ');
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    /// <summary>A body that is announced and never arrives.</summary>
    private sealed class SilentStream : UnseekableStream
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task IsBeingRead => _reading.Task;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private abstract class UnseekableStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }
    }
}
