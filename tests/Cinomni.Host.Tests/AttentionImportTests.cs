using Cinomni.Acquisition.Contracts;
using Cinomni.Host.Operations.Attention;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Failures;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Host.Tests;

/// <summary>
/// Which imports the attention list shows: those nobody else will deal with, and not the ones that are
/// moving, that wait for a disk they look at again by themselves, that a person ended, or that are history.
/// </summary>
public sealed class AttentionImportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static ImportJobSummary Job(
        ImportJobState state,
        Failure? failure = null,
        DateTimeOffset? waitingSince = null,
        ImportAction[]? actions = null) => new(
            new ImportJobId(Uuid7.New()), Uuid7.New(), Uuid7.New(), state, "/staging/x", null, null, failure?.Reason,
            Failure: failure, WaitingSince: waitingSince, NextAttemptAt: waitingSince is null ? null : Now.AddMinutes(10),
            UpdatedAt: Now.AddHours(-1),
            Actions: actions ?? [ImportAction.Retry, ImportAction.Discard]);

    private static readonly Failure DiskFull = new("The library disk is full.", FailureClass.Environment, ImportReasons.StorageLow);

    [Fact]
    public void An_import_in_flight_is_not_listed()
    {
        Assert.Null(AttentionReader.ImportItem(Job(ImportJobState.Pending), IntentState.Importing, Now, "Film"));
    }

    [Fact]
    public void An_import_waiting_for_a_disk_is_left_alone_until_it_has_waited_long_and_then_only_warns()
    {
        var recent = Job(ImportJobState.Pending, DiskFull, Now.AddMinutes(-5));
        var long_ = Job(ImportJobState.Pending, DiskFull, Now.AddHours(-2));

        Assert.Null(AttentionReader.ImportItem(recent, IntentState.Importing, Now, "Film"));
        var item = AttentionReader.ImportItem(long_, IntentState.Importing, Now, "Film");
        Assert.NotNull(item);
        Assert.Equal("Warning", item.Severity);
        Assert.Contains("tries again by itself", item.Next, StringComparison.Ordinal);

        // A retry of the wait keeps the key: nothing new is raised for it.
        var later = long_ with { UpdatedAt = Now };
        Assert.Equal(item.Key, AttentionReader.ImportItem(later, IntentState.Importing, Now.AddHours(1), "Film")!.Key);
    }

    [Fact]
    public void A_parked_import_whose_goal_waits_for_it_needs_a_decision()
    {
        var parked = Job(ImportJobState.Unmatched, DiskFull);

        var item = AttentionReader.ImportItem(parked, IntentState.Importing, Now, "Film");

        Assert.NotNull(item);
        Assert.Equal("Error", item.Severity);
    }

    [Fact]
    public void An_import_a_person_discarded_is_not_listed_after_the_decision()
    {
        var discarded = Job(
            ImportJobState.Rejected, new Failure("An administrator discarded this import.", FailureClass.Manual, ImportReasons.Discarded));

        Assert.Null(AttentionReader.ImportItem(discarded, IntentState.Importing, Now, "Film"));
    }

    [Theory]
    [InlineData(IntentState.Available)]
    [InlineData(IntentState.Exhausted)]
    [InlineData(IntentState.Cancelled)]
    public void An_old_rejected_import_whose_goal_is_over_is_not_listed(IntentState goal)
    {
        var old = Job(ImportJobState.Rejected, DiskFull);

        Assert.Null(AttentionReader.ImportItem(old, goal, Now, "Film"));
        Assert.Null(AttentionReader.ImportItem(old, null, Now, "Film"));
    }

    [Fact]
    public void A_bad_release_is_left_to_its_goal_which_looks_for_another()
    {
        var bad = Job(ImportJobState.Rejected, new Failure("Not a video.", FailureClass.Release, ImportReasons.UnreadableMedia));

        Assert.Null(AttentionReader.ImportItem(bad, IntentState.Searching, Now, "Film"));
    }
}
