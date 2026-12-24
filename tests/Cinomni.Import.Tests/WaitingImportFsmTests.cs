using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;

namespace Cinomni.Import.Tests;

/// <summary>
/// The import machine while something outside it keeps it waiting, and what an administrator can do with a
/// job: which transitions are legal, and what each leaves on record. No database.
/// </summary>
public sealed class WaitingImportFsmTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly Failure DiskFull = new("The disk is full.", FailureClass.Environment, ImportReasons.StorageLow);

    private static readonly Failure NotAVideo = new("It is not a video.", FailureClass.Release, ImportReasons.UnreadableMedia);

    [Fact]
    public void Each_wait_is_twice_as_long_as_the_last_up_to_an_hour()
    {
        var job = NewJob();
        var waits = new List<double>();
        for (var time = 0; time < 9; time++)
        {
            job.Defer(DiskFull, Now);
            waits.Add((job.NextAttemptAt!.Value - Now).TotalMinutes);
        }

        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60, 60], waits);
        Assert.Equal(Now, job.WaitingSince);
    }

    [Fact]
    public void A_library_that_may_not_be_written_to_is_waited_for_without_end()
    {
        var job = NewJob();
        job.Defer(DiskFull, Now);
        for (var time = 0; time < 2 * ImportJob.MaxDeferrals; time++)
        {
            job.Defer(new Failure("Not Cinomni's.", FailureClass.Environment, ImportReasons.LibraryConflict), Now);
            Assert.Equal(Now.AddMinutes(10), job.NextAttemptAt);
        }

        Assert.True(job.IsWaitingForStorageOrTools);
        Assert.False(job.HasWaitedTooLong);

        // And it did not use up the patience for what comes after it.
        job.Defer(DiskFull, Now);
        Assert.Equal((2, Now.AddMinutes(2)), (job.Deferrals, job.NextAttemptAt));
    }

    [Fact]
    public void Another_problem_gets_a_line_of_its_own_and_the_same_one_does_not()
    {
        var job = NewJob();

        job.Defer(DiskFull, Now);
        job.Defer(DiskFull, Now.AddMinutes(1));
        job.Defer(new Failure("Not mounted.", FailureClass.Environment, ImportReasons.LibraryUnavailable), Now.AddMinutes(3));

        Assert.Equal(["The disk is full.", "Not mounted."], job.History.Where(h => h.Trigger == "Deferred").Select(h => h.Note));
        Assert.Equal(Now, job.WaitingSince);
    }

    [Theory]
    [InlineData(ImportJobState.Unmatched)]
    [InlineData(ImportJobState.Rejected)]
    [InlineData(ImportJobState.Registered)]
    [InlineData(ImportJobState.Operating)]
    public void A_job_that_ended_or_is_moving_files_cannot_be_put_off(ImportJobState state)
    {
        var job = JobIn(state);
        var lines = job.History.Count;

        Assert.Throws<InvalidOperationException>(() => job.Defer(DiskFull, Now));

        Assert.Equal((state, lines), (job.State, job.History.Count));
    }

    [Fact]
    public void Registering_forgets_what_the_job_had_waited_for()
    {
        var job = NewJob();
        job.Defer(DiskFull, Now);
        var match = MatchOne(job);
        job.Approve(Now);
        job.PlanOperation(match, FileOperationType.Hardlink, "/lib/movie.mkv");
        match.MarkOperated("/lib/movie.mkv");
        job.MarkOperated(Now);
        match.MarkProbed(MediaInfo.Empty);

        job.Register(Now);

        Assert.Null(job.LastFailure);
        Assert.Equal((null, null, 0), (job.WaitingSince, job.NextAttemptAt, job.Deferrals));
    }

    [Fact]
    public void A_job_whose_only_file_the_library_already_had_registers_with_that_asset()
    {
        var job = NewJob();
        var match = MatchOne(job);
        var asset = Guid.NewGuid();
        match.MarkAlreadyRegistered(asset, "/lib/movie.mkv");
        job.Approve(Now);
        job.MarkOperated(Now);

        Assert.Empty(job.Register(Now));

        Assert.Equal((ImportJobState.Registered, (Guid?)asset), (job.State, job.AssetId));
        Assert.NotEqual(asset, match.AssetId);
        Assert.False(match.IsLanded);
        Assert.False(job.HasUnfinishedWork);
    }

    [Fact]
    public void Failing_unexpectedly_counts_as_cut_short_until_a_person_retries()
    {
        var job = NewJob();
        for (var time = 0; time < ImportJob.MaxRecoveryAttempts; time++)
        {
            Assert.False(job.IsRecoveryExhausted);
            job.FailUnexpectedly("It broke.", Now);
        }

        Assert.True(job.IsRecoveryExhausted);

        job.RetryByHand(Now);

        Assert.False(job.IsRecoveryExhausted);
        Assert.Null(job.LastFailure);
        Assert.Equal(Now + ImportJob.HandOutLease, job.NextAttemptAt);
    }

    public static TheoryData<ImportJobState, bool, bool, bool> Possible => new()
    {
        // state, retry, rematch, discard
        { ImportJobState.Pending, true, true, true },
        { ImportJobState.Unmatched, true, true, true },
        { ImportJobState.Rejected, true, true, true },
        { ImportJobState.Registered, false, false, false },
        { ImportJobState.Matching, false, false, false },
        { ImportJobState.Deciding, false, false, false },
        { ImportJobState.Operating, false, false, false },
    };

    [Theory]
    [MemberData(nameof(Possible))]
    public void What_an_administrator_can_do_depends_on_where_the_job_is(
        ImportJobState state, bool retry, bool rematch, bool discard)
    {
        var chosen = new Dictionary<int, ChosenUnits> { [0] = new([Guid.NewGuid()], 1, [1]) };

        Check(retry, JobIn(state), job => job.CanRetry, job => job.RetryByHand(Now));
        Check(rematch, JobIn(state), job => job.CanRematch, job => job.RematchByHand(chosen, Now));
        Check(discard, JobIn(state), job => job.CanDiscard, job => job.DiscardByHand(false, Now));

        static void Check(bool possible, ImportJob job, Func<ImportJob, bool> isPossible, Action<ImportJob> act)
        {
            var before = (job.State, job.History.Count);
            Assert.Equal(possible, isPossible(job));
            if (possible)
            {
                act(job);
                return;
            }

            Assert.Throws<InvalidOperationException>(() => act(job));
            Assert.Equal(before, (job.State, job.History.Count));
        }
    }

    [Fact]
    public void An_import_discarded_with_its_files_is_over_for_good()
    {
        var job = JobIn(ImportJobState.Rejected);
        job.DiscardByHand(withFiles: false, Now);
        Assert.True(job.CanRetry);

        job.DiscardByHand(withFiles: true, Now);

        Assert.False(job.CanRetry || job.CanRematch || job.CanDiscard);
        Assert.Equal((FailureClass.Manual, ImportReasons.Discarded), (job.LastFailure!.Class, job.LastFailure.Code));
    }

    [Fact]
    public void A_rematch_of_a_file_that_is_already_in_the_library_is_refused_whole()
    {
        var job = NewJob();
        job.BeginMatching(Now);
        var matches = job.RecordMatches(
            [new ImportFileCandidate("/pack/a.mkv", 1, "a"), new ImportFileCandidate("/pack/b.mkv", 1, "b")], Now);
        matches[0].MarkAlreadyRegistered(Guid.NewGuid(), "/lib/a.mkv");
        matches[1].MarkUnresolved("It names no episode.");
        job.Reject(NotAVideo, Now);
        var units = new ChosenUnits([Guid.NewGuid()], 1, [1]);

        Assert.Throws<InvalidOperationException>(
            () => job.RematchByHand(new Dictionary<int, ChosenUnits> { [0] = units, [1] = units }, Now));

        Assert.False(matches[1].UnitsChosenByHand);
        Assert.Equal(ImportJobState.Rejected, job.State);
    }

    [Fact]
    public void A_chosen_file_keeps_what_it_was_told_when_it_is_looked_at_again()
    {
        var job = NewJob();
        var match = MatchOne(job);
        match.MarkUnresolved("It names no episode.");
        job.Reject(NotAVideo, Now);
        var unit = Guid.NewGuid();
        job.RematchByHand(new Dictionary<int, ChosenUnits> { [0] = new([unit], 1, [4]) }, Now);

        job.BeginMatching(Now);
        job.RecordMatches([new ImportFileCandidate(match.SourcePath, 1000, "h")], Now);

        Assert.True(match.UnitsChosenByHand);
        Assert.Equal([unit], match.UnitIds);
        Assert.Equal(ImportFileMatchState.Planned, match.State);
    }

    [Fact]
    public void Standing_down_leaves_an_import_a_person_can_still_ask_for()
    {
        var job = NewJob();
        job.Defer(DiskFull, Now);

        job.StandDown("The goal moved on.", Now);

        Assert.Equal((ImportJobState.Unmatched, ImportReasons.GoalMovedOn), (job.State, job.ReasonCode));
        Assert.True(job.CanRetry);
        Assert.Throws<InvalidOperationException>(() => job.StandDown("Again.", Now));
    }

    private static ImportJob NewJob() => ImportJob.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/data/staging/Movie.2024", Now);

    private static ImportFileMatch MatchOne(ImportJob job)
    {
        job.BeginMatching(Now);
        return job.RecordMatch("/data/staging/Movie.2024/movie.mkv", 1000, "h", Now);
    }

    private static ImportJob JobIn(ImportJobState state)
    {
        var job = NewJob();
        if (state is ImportJobState.Matching)
        {
            job.BeginMatching(Now);
            return job;
        }

        var match = MatchOne(job);
        switch (state)
        {
            case ImportJobState.Deciding:
                break;
            case ImportJobState.Rejected:
                match.MarkFailed("It is not a video.", ImportReasons.UnreadableMedia);
                job.Reject(NotAVideo, Now);
                break;
            case ImportJobState.Pending:
                match.MarkFailed("The disk is full.", ImportReasons.StorageLow);
                job.Defer(DiskFull, Now);
                break;
            case ImportJobState.Unmatched:
                match.MarkFailed("The disk is full.", ImportReasons.StorageLow);
                job.Defer(DiskFull, Now);
                job.ExhaustRecovery(DiskFull, Now);
                break;
            case ImportJobState.Operating:
                job.Approve(Now);
                break;
            case ImportJobState.Registered:
                job.Approve(Now);
                job.PlanOperation(match, FileOperationType.Hardlink, "/lib/movie.mkv");
                match.MarkOperated("/lib/movie.mkv");
                job.MarkOperated(Now);
                match.MarkProbed(MediaInfo.Empty);
                job.Register(Now);
                break;
        }

        Assert.Equal(state, job.State);
        return job;
    }
}
