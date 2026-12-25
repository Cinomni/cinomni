using System.Text.Json;
using Cinomni.Host.SystemInfo;
using Cinomni.Operations.Persistence;
using Cinomni.Operations.Settings;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Host.Updates;

/// <summary>How the version that runs here stands against the newest one its channel offers.</summary>
internal enum UpdateState
{
    /// <summary>The check is off and nothing is asked.</summary>
    Off,

    /// <summary>It is on, and no check has succeeded yet.</summary>
    NotChecked,

    /// <summary>The releases are known and none of them is in the chosen channel.</summary>
    NothingInChannel,

    UpToDate,
    UpdateAvailable,

    /// <summary>What runs here is ahead of the channel: a build from source, or a prerelease on a calmer channel.</summary>
    InstalledIsNewer,

    /// <summary>This build does not carry a version that can be compared.</summary>
    InstalledIsUnknown,

    /// <summary>Nothing newer is known, and that was learned too long ago to say that there is nothing.</summary>
    AnswerIsOld,
}

/// <summary>What the console shows about new releases.</summary>
internal sealed record UpdateStatus(
    ReleaseChannel Channel,
    UpdateState State,
    string Installed,
    PublishedRelease? Newest,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessAt,
    string? FailureReason,
    int? FailureStatus,
    DateTimeOffset? NextCheckAt);

/// <summary>What asking for a check came to. Whether GitHub answered is in the status, not here.</summary>
internal enum CheckOutcome
{
    /// <summary>GitHub was asked; the status says what it answered.</summary>
    Asked,

    /// <summary>The check is off. Nothing was asked.</summary>
    Off,

    /// <summary>It was asked too recently, or a rate limit has not passed. Nothing was asked.</summary>
    TooSoon,
}

/// <summary>
/// The optional check for new releases: whether one may be made now, what it learned, and how the
/// installed version compares. It only ever tells: nothing here downloads or installs anything.
/// <para>
/// Every wait lives in the database and is taken with one conditional update, so the button, the job and a
/// restart share the same limits and two requests at once make a single one to GitHub.
/// </para>
/// </summary>
internal sealed class ReleaseCheck(
    OperationsDbContext dbContext,
    IReleaseFeed feed,
    ILiveOptions<ReleaseCheckOptions> options,
    BuildInfo build,
    TimeProvider clock)
{
    /// <summary>The least time between two requests, whoever asks. GitHub allows 60 an hour to an address.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromMinutes(5);

    /// <summary>How often it is checked by itself.</summary>
    public static readonly TimeSpan Cadence = TimeSpan.FromDays(1);

    /// <summary>How long an answer stands for "there is nothing newer": a missed check or two, and no more.</summary>
    public static readonly TimeSpan GoodFor = 3 * Cadence;

    /// <summary>The wait after a first failure. It doubles with each one that follows, up to <see cref="Cadence"/>.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromHours(1);

    /// <summary>No wait is written further ahead than <see cref="Cadence"/>; one found beyond this is a clock that moved.</summary>
    private static readonly TimeSpan Horizon = Cadence + TimeSpan.FromHours(1);

    /// <param name="scheduled">True for the job, which also waits for the check to be due.</param>
    /// <param name="cancellationToken">Cancels the check. What was started is then recorded as unfinished.</param>
    public async Task<CheckOutcome> RunAsync(bool scheduled, CancellationToken cancellationToken = default)
    {
        if (options.Current.Channel == ReleaseChannel.Off)
        {
            return CheckOutcome.Off;
        }

        if (!await TryClaimAsync(scheduled, cancellationToken))
        {
            return CheckOutcome.TooSoon;
        }

        // Outside any transaction: the claim is committed, and the answer is written once there is one.
        var known = await ReadAsync(cancellationToken);
        // Only a list that can still be read is worth asking about: "it has not changed" repairs nothing.
        var etag = StoredReleases.Read(known?.Releases) is null ? null : known?.ETag;
        var answer = await feed.ReadAsync(etag, cancellationToken);
        await RecordAsync(answer, known?.ConsecutiveFailures ?? 0, cancellationToken);
        return CheckOutcome.Asked;
    }

    public async Task<UpdateStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        var channel = options.Current.Channel;
        var record = await ReadAsync(cancellationToken);
        var releases = StoredReleases.Read(record?.Releases);
        var newest = releases?.Where(release => channel.Includes(release.Version)).MaxBy(release => release.Version);

        return new UpdateStatus(
            channel,
            Dated(StateOf(channel, releases is not null, newest), record?.LastSuccessAt),
            build.InformationalVersion,
            newest,
            record?.LastAttemptAt,
            record?.LastSuccessAt,
            record?.FailureReason,
            record?.FailureStatus,
            channel == ReleaseChannel.Off ? null : record?.DueAt);
    }

    /// <summary>When a check may be asked for again, for a caller that was told it is too soon.</summary>
    public async Task<TimeSpan> WaitAsync(CancellationToken cancellationToken = default)
    {
        var wait = (await ReadAsync(cancellationToken))?.NotBefore - clock.GetUtcNow();
        return wait > TimeSpan.Zero ? wait.Value : TimeSpan.Zero;
    }

    /// <summary>
    /// An old answer can still say that there is something newer. It cannot say that there is not: the check may have
    /// been off for months, or a backup from then restored.
    /// </summary>
    private UpdateState Dated(UpdateState state, DateTimeOffset? learnedAt) =>
        state is UpdateState.UpToDate or UpdateState.NothingInChannel or UpdateState.InstalledIsNewer
        && clock.GetUtcNow() - learnedAt > GoodFor
            ? UpdateState.AnswerIsOld
            : state;

    private UpdateState StateOf(ReleaseChannel channel, bool isKnown, PublishedRelease? newest)
    {
        if (channel == ReleaseChannel.Off)
        {
            return UpdateState.Off;
        }

        if (newest is null)
        {
            return isKnown ? UpdateState.NothingInChannel : UpdateState.NotChecked;
        }

        if (!SemanticVersion.TryParse(build.InformationalVersion, out var installed))
        {
            return UpdateState.InstalledIsUnknown;
        }

        return installed.CompareTo(newest.Version) switch
        {
            0 => UpdateState.UpToDate,
            < 0 => UpdateState.UpdateAvailable,
            _ => UpdateState.InstalledIsNewer,
        };
    }

    /// <summary>
    /// Takes the right to ask, or finds it is not time. It is written as a failure until the answer is in:
    /// a process that dies here leaves a check that did not finish, and the usual wait before the next.
    /// </summary>
    private async Task<bool> TryClaimAsync(bool scheduled, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var horizon = now + Horizon;

        await dbContext.Database.ExecuteSqlAsync(
            $"INSERT INTO operations.release_check (id) VALUES ({ReleaseCheckRecord.SingleId}) ON CONFLICT (id) DO NOTHING",
            cancellationToken);

        var claimed = await dbContext.ReleaseChecks
            .Where(record => record.NotBefore == null || record.NotBefore <= now || record.NotBefore > horizon)
            .Where(record => !scheduled || record.DueAt == null || record.DueAt <= now || record.DueAt > horizon)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(record => record.LastAttemptAt, now)
                    .SetProperty(record => record.NotBefore, now + MinimumGap)
                    .SetProperty(record => record.DueAt, now + FirstRetry)
                    .SetProperty(record => record.FailureReason, ReleaseCheckFailure.Unfinished)
                    .SetProperty(record => record.FailureStatus, (int?)null),
                cancellationToken);
        return claimed > 0;
    }

    /// <summary>
    /// Written as an update of its own rather than through a tracked row: the job runs on the command
    /// worker's context, and nothing of this may be left behind in it.
    /// </summary>
    private async Task RecordAsync(FeedAnswer answer, int failuresBefore, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var notBefore = Later(now + MinimumGap, Earlier(answer.NotBefore, now + Cadence));
        var failure = answer as FeedAnswer.Failed;
        var failures = failure is null ? 0 : failuresBefore + 1;
        var dueAt = failure is null ? now + Cadence : Later(now + RetryDelay(failures), notBefore);

        await dbContext.ReleaseChecks.ExecuteUpdateAsync(
            set =>
            {
                set.SetProperty(record => record.NotBefore, notBefore)
                    .SetProperty(record => record.DueAt, dueAt)
                    .SetProperty(record => record.FailureReason, failure?.Reason)
                    .SetProperty(record => record.FailureStatus, failure?.Status)
                    .SetProperty(record => record.ConsecutiveFailures, failures);

                if (failure is null)
                {
                    set.SetProperty(record => record.LastSuccessAt, now);
                }

                if (answer is FeedAnswer.Listed listed)
                {
                    set.SetProperty(record => record.ETag, listed.ETag)
                        .SetProperty(record => record.Releases, StoredReleases.Write(listed.Releases));
                }
            },
            cancellationToken);
    }

    private Task<ReleaseCheckRecord?> ReadAsync(CancellationToken cancellationToken) =>
        dbContext.ReleaseChecks.AsNoTracking().SingleOrDefaultAsync(cancellationToken);

    internal static TimeSpan RetryDelay(int consecutiveFailures)
    {
        // Five doublings already pass a day, so the exponent never needs to grow beyond that.
        var delay = FirstRetry * (1 << Math.Clamp(consecutiveFailures - 1, 0, 5));
        return delay < Cadence ? delay : Cadence;
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? left, DateTimeOffset right) => left is null || left < right ? left : right;

    private static DateTimeOffset Later(DateTimeOffset left, DateTimeOffset? right) => right > left ? right.Value : left;
}

/// <summary>
/// The known releases as they are kept: a version and a date. Read back through the same parser that let
/// them in, so a row somebody edited cannot put an address of its own in the console.
/// </summary>
internal static class StoredReleases
{
    private sealed record Entry(string Version, DateTimeOffset PublishedAt);

    public static string Write(IEnumerable<PublishedRelease> releases) =>
        JsonSerializer.Serialize(releases.Select(release => new Entry(release.Version.ToString(), release.PublishedAt)));

    /// <summary>Null when nothing has been learned yet, or what is stored cannot be read.</summary>
    public static IReadOnlyList<PublishedRelease>? Read(string? stored)
    {
        if (stored is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(stored)?
                .Select(entry => SemanticVersion.TryParse(entry.Version, out var version)
                    ? new PublishedRelease(version, entry.PublishedAt)
                    : null)
                .OfType<PublishedRelease>()
                .ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
