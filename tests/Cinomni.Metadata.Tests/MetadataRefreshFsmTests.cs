using Cinomni.Metadata.Persistence;

namespace Cinomni.Metadata.Tests;

/// <summary>Pure unit tests for the metadata-refresh finite-state machine (no database).</summary>
public sealed class MetadataRefreshFsmTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    private static RefreshState New() => RefreshState.Create(Guid.NewGuid(), "tmdb", Now);

    [Fact]
    public void Create_starts_idle_and_should_refresh()
    {
        var state = New();

        Assert.Equal(MetadataRefreshStatus.Idle, state.Status);
        Assert.Equal(0, state.Attempts);
        Assert.True(state.ShouldRefresh(Now, Ttl));
    }

    [Fact]
    public void Happy_path_reaches_fresh_and_is_not_eligible_until_stale()
    {
        var state = New();
        var snapshotId = Guid.NewGuid();

        state.BeginRefresh(Now);
        Assert.Equal(MetadataRefreshStatus.Refreshing, state.Status);
        Assert.Equal(1, state.Attempts);
        Assert.False(state.ShouldRefresh(Now, Ttl)); // in progress

        state.MarkFresh(snapshotId, Now);
        Assert.Equal(MetadataRefreshStatus.Fresh, state.Status);
        Assert.Equal(snapshotId, state.SnapshotId);
        Assert.False(state.ShouldRefresh(Now, Ttl));                 // fresh within TTL
        Assert.True(state.ShouldRefresh(Now + Ttl, Ttl));            // stale past TTL
    }

    [Fact]
    public void A_success_resets_the_attempt_counter_so_failures_are_counted_consecutively()
    {
        var state = New();

        // A first attempt fails (backoff counts attempt 1)...
        state.BeginRefresh(Now);
        state.MarkFailed(Now.AddMinutes(5), Now);
        Assert.Equal(1, state.Attempts);

        // ...then a later attempt succeeds: the counter resets, so a future blip starts fresh.
        state.BeginRefresh(Now.AddMinutes(5));
        Assert.Equal(2, state.Attempts);
        state.MarkFresh(Guid.NewGuid(), Now.AddMinutes(5));
        Assert.Equal(0, state.Attempts);
    }

    [Fact]
    public void A_failure_backs_off_then_becomes_eligible_again()
    {
        var state = New();
        var nextEligible = Now.AddMinutes(30);

        state.BeginRefresh(Now);
        state.MarkFailed(nextEligible, Now);

        Assert.Equal(MetadataRefreshStatus.Failed, state.Status);
        Assert.Null(state.SnapshotId);
        Assert.False(state.ShouldRefresh(Now, Ttl));                 // still backing off
        Assert.True(state.ShouldRefresh(nextEligible, Ttl));         // backoff elapsed
    }

    [Fact]
    public void A_refresh_someone_asked_for_runs_within_the_ttl_and_the_backoff_but_never_beside_another()
    {
        // The scheduled path waits out the TTL and a failure's backoff; a person pressing "Refresh
        // metadata" does not, or the button says "queued" and then does nothing for seven days.
        var fresh = New();
        fresh.BeginRefresh(Now);
        fresh.MarkFresh(Guid.NewGuid(), Now);
        Assert.False(fresh.ShouldRefresh(Now, Ttl));
        Assert.True(fresh.CanRefreshOnRequest());

        var backingOff = New();
        backingOff.BeginRefresh(Now);
        backingOff.MarkFailed(Now.AddMinutes(30), Now);
        Assert.False(backingOff.ShouldRefresh(Now, Ttl));
        Assert.True(backingOff.CanRefreshOnRequest());

        Assert.True(New().CanRefreshOnRequest());

        // One already under way is still the only one: two fetches would race to write the snapshot.
        var running = New();
        running.BeginRefresh(Now);
        Assert.False(running.CanRefreshOnRequest());
    }

    [Fact]
    public void A_refresh_queued_before_force_existed_still_reads_as_an_ordinary_one()
    {
        // Commands outlive a deploy in operations.command; one written by the previous build has no
        // "force" field and must not stop deserializing, nor become forced.
        const string queuedByThePreviousBuild =
            "{\"workId\":\"01a25c48-bfd1-73ae-af8c-d179e2e2fe00\",\"provider\":\"tmdb\",\"externalId\":\"329865\",\"kind\":1}";

        var command = (Cinomni.Metadata.Messaging.RefreshMetadataCommand)new Cinomni.Operations.Messaging.MessageSerializer()
            .Deserialize(queuedByThePreviousBuild, typeof(Cinomni.Metadata.Messaging.RefreshMetadataCommand));

        Assert.Equal("329865", command.ExternalId);
        Assert.False(command.Force);
    }

    [Fact]
    public void Illegal_transition_is_rejected_and_leaves_state_untouched()
    {
        var state = New(); // Idle

        Assert.Throws<InvalidOperationException>(() => state.MarkFresh(Guid.NewGuid(), Now));
        Assert.Equal(MetadataRefreshStatus.Idle, state.Status);
    }
}
