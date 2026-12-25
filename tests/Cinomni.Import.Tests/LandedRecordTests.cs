using Cinomni.Import.Application;
using Cinomni.Import.Files;

namespace Cinomni.Import.Tests;

/// <summary>What the landings on record say about a file in the library: that an import put it there, or not.</summary>
public sealed class LandedRecordTests
{
    private const string Here = "/library/film/film.mkv";
    private const string Elsewhere = "/old-library/film/film.mkv";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid First = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Unknown = Guid.NewGuid();

    [Fact]
    public void Nothing_on_record_proves_nothing()
    {
        Assert.False(Record().Holds(Here, [First], Content("one")));
        Assert.False(Record(Landing(Elsewhere, First, "one", 1)).Holds(Here, [Unknown], Content("one")));
    }

    [Fact]
    public void What_landed_is_an_imports_wherever_the_file_is_now()
    {
        Assert.True(Record(Landing(Here, First, "one", 1)).Holds(Here, [], Content("one")));
        Assert.True(Record(Landing(Elsewhere, First, "one", 1)).Holds(Here, [First], Content("one")));
        Assert.False(Record(Landing(Here, First, "one", 1)).Holds(Here, [First], Content("another")));
    }

    [Theory]
    [InlineData(Here)]
    [InlineData(Elsewhere)]
    public void Only_the_last_one_that_landed_in_a_place_can_be_there(string place)
    {
        var record = Record(Landing(place, First, "one", 1), Landing(place, Second, "two", 2));

        Assert.True(record.Holds(Here, [First, Second], Content("two")));
        Assert.False(record.Holds(Here, [First, Second], Content("one")));
        Assert.False(record.Holds(Here, [First], Content("one")));
    }

    [Fact]
    public void A_copy_that_took_over_another_files_asset_is_known_by_its_own_place()
    {
        var record = Record(Landing(Here, First, "one", 1), Landing("/library/film/better.mkv", Second, "two", 2));

        Assert.True(record.Holds(Here, [Second], Content("one")));
    }

    [Theory]
    [InlineData(Here)]
    [InlineData(Elsewhere)]
    public void A_file_that_was_set_aside_and_is_there_again_was_put_back_by_somebody(string from)
    {
        var landing = Landing(Elsewhere, First, "one", 1);

        Assert.False(new LandedRecord([landing], [new SetAsideFile(from, Now.AddDays(2))]).Holds(Here, [First], Content("one")));
        // One that was set aside before it landed was the one that was there before it.
        Assert.True(new LandedRecord([landing], [new SetAsideFile(from, Now)]).Holds(Here, [First], Content("one")));
    }

    [Fact]
    public void A_file_that_had_another_name_when_the_next_one_landed_is_still_an_imports()
    {
        const string Renamed = "/library/film/renamed.mkv";
        LandedFile[] landings = [Landing(Here, First, "one", 1), Landing(Here, Second, "two", 2)];

        Assert.True(Record(landings).Holds(Renamed, [First], Content("one"), playedUntilNow: First));
        // Only while it is being replaced: not later, nor in the place of the other, nor once it was set aside.
        Assert.False(Record(landings).Holds(Renamed, [First], Content("one")));
        Assert.False(Record(landings).Holds(Here, [First], Content("one"), playedUntilNow: First));
        Assert.False(new LandedRecord(landings, [new SetAsideFile(Renamed, Now.AddDays(2))]).Holds(Renamed, [First], Content("one"), playedUntilNow: First));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(-1, true)]
    [InlineData(60, false)]
    [InlineData(-60, false)]
    public void What_was_written_at_another_time_is_not_what_landed(int seconds, bool isTheSame)
    {
        // The fingerprint is of the beginning of the file and its length. Written over behind that, it is another film.
        var writtenAt = Now.AddDays(-30);
        var record = Record(Landing(Here, First, "one", 1) with { ContentWrittenAt = writtenAt });

        Assert.Equal(isTheSame, record.Holds(Here, [First], new FileContent("one", writtenAt.AddSeconds(seconds))));
    }

    [Theory]
    [InlineData(-30, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Without_that_time_on_record_what_was_written_after_the_landing_is_not_what_landed(int day, bool isTheSame)
    {
        // As every landing of an earlier version is: a link and a copy keep the time the download was written.
        var record = Record(Landing(Here, First, "one", 1));

        Assert.Equal(isTheSame, record.Holds(Here, [First], new FileContent("one", Now.AddDays(day))));
    }

    private static FileContent Content(string fingerprint) => new(fingerprint, Now.AddDays(-30));

    private static LandedRecord Record(params LandedFile[] landings) => new(landings, []);

    private static LandedFile Landing(string path, Guid assetId, string fingerprint, int day) =>
        new(path, assetId, fingerprint, Guid.NewGuid(), Now.AddDays(day));
}
