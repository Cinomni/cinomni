using Cinomni.Import.Application;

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
    public void Nothing_on_record_says_nothing()
    {
        Assert.Null(Record().Holds(Here, [First], "one"));
        Assert.Null(Record(Landing(Elsewhere, First, "one", 1)).Holds(Here, [Unknown], "one"));
    }

    [Fact]
    public void What_landed_is_an_imports_wherever_the_file_is_now()
    {
        Assert.True(Record(Landing(Here, First, "one", 1)).Holds(Here, [], "one"));
        Assert.True(Record(Landing(Elsewhere, First, "one", 1)).Holds(Here, [First], "one"));
        Assert.False(Record(Landing(Here, First, "one", 1)).Holds(Here, [First], "another"));
    }

    [Theory]
    [InlineData(Here)]
    [InlineData(Elsewhere)]
    public void Only_the_last_one_that_landed_in_a_place_can_be_there(string place)
    {
        var record = new LandedRecord(
            [Landing(place, First, "one", 1), Landing(place, Second, "two", 2)],
            [new SetAsideFile(place, Now.AddDays(2), IsForItsPlace: true)]);

        Assert.True(record.Holds(Here, [First, Second], "two"));
        Assert.False(record.Holds(Here, [First, Second], "one"));
        Assert.False(record.Holds(Here, [First], "one") ?? false);
    }

    [Fact]
    public void A_copy_that_took_over_another_files_asset_is_known_by_its_own_place()
    {
        var record = Record(Landing(Here, First, "one", 1), Landing("/library/film/better.mkv", Second, "two", 2));

        Assert.True(record.Holds(Here, [Second], "one"));
    }

    [Theory]
    [InlineData(Here)]
    [InlineData(Elsewhere)]
    public void A_file_that_was_set_aside_and_is_there_again_was_put_back_by_somebody(string from)
    {
        var landing = Landing(Elsewhere, First, "one", 1);

        Assert.False(new LandedRecord([landing], [new SetAsideFile(from, Now.AddDays(2))]).Holds(Here, [First], "one"));
        // One that was set aside before it landed was the one that was there before it.
        Assert.True(new LandedRecord([landing], [new SetAsideFile(from, Now)]).Holds(Here, [First], "one"));
    }

    [Fact]
    public void A_file_that_had_another_name_when_the_next_one_landed_is_still_an_imports()
    {
        const string Renamed = "/library/film/renamed.mkv";
        LandedFile[] landings = [Landing(Here, First, "one", 1), Landing(Here, Second, "two", 2)];

        Assert.True(new LandedRecord(landings, []).Holds(Renamed, [First], "one"));
        // Not when nothing says that Cinomni knows it by that name, nor when it had to make room, nor once it was set aside.
        Assert.Null(new LandedRecord(landings, []).Holds(Renamed, [], "one"));
        Assert.False(new LandedRecord(landings, [new SetAsideFile(Here, Now.AddDays(2), IsForItsPlace: true)]).Holds(Renamed, [First], "one"));
        Assert.False(new LandedRecord(landings, [new SetAsideFile(Renamed, Now.AddDays(2))]).Holds(Renamed, [First], "one"));
    }

    [Fact]
    public void Making_room_for_a_file_says_nothing_against_that_file()
    {
        LandedFile[] landings = [Landing(Here, First, "one", 1), Landing(Here, Second, "two", 2)];
        var record = new LandedRecord(landings, [new SetAsideFile(Here, Now.AddDays(2), IsForItsPlace: true)]);

        Assert.True(record.Holds(Here, [Second], "two"));
        Assert.False(record.Holds(Here, [Second], "one"));
    }

    private static LandedRecord Record(params LandedFile[] landings) => new(landings, []);

    private static LandedFile Landing(string path, Guid assetId, string fingerprint, int day) =>
        new(path, assetId, fingerprint, Guid.NewGuid(), Now.AddDays(day));
}
