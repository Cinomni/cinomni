using System.Globalization;
using System.Text;
using Cinomni.Downloads.Usenet;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// What an NZB is to this installation: which files are fetched, which only when par2 asks for them,
/// and which release it will not take at all.
/// </summary>
public sealed class UsenetReleaseTests
{
    [Theory]
    [InlineData("Film.mkv", NzbFileRole.Video)]
    [InlineData("Film.part01.rar", NzbFileRole.Archive)]
    [InlineData("Film.rar", NzbFileRole.Archive)]
    [InlineData("Film.r00", NzbFileRole.Archive)]
    [InlineData("Film.s01", NzbFileRole.Archive)]
    [InlineData("Film.7z", NzbFileRole.Archive)]
    [InlineData("Film.7z.001", NzbFileRole.Archive)]
    [InlineData("Film.zip", NzbFileRole.Archive)]
    [InlineData("Film.z01", NzbFileRole.Archive)]
    [InlineData("release.001", NzbFileRole.Archive)]
    [InlineData("Film.mkv.001", NzbFileRole.SplitVideo)]
    [InlineData("Film.par2", NzbFileRole.ParityIndex)]
    [InlineData("Film.vol07+08.par2", NzbFileRole.ParityRecovery)]
    [InlineData("Film.VOL0+1.PAR2", NzbFileRole.ParityRecovery)]
    [InlineData("Film.nfo", NzbFileRole.Other)]
    [InlineData("Film.sfv", NzbFileRole.Other)]
    [InlineData("Film", NzbFileRole.Other)]
    public void A_file_is_known_by_its_name(string name, NzbFileRole role) =>
        Assert.Equal(role, NzbPolicy.Role(name));

    [Theory]
    [InlineData("Film.vol07+08.par2", 8)]
    [InlineData("Film.vol0+1.par2", 1)]
    [InlineData("Film.par2", null)]
    [InlineData("Film.vol07.par2", null)]
    public void A_recovery_volume_says_how_many_blocks_it_holds(string name, int? blocks) =>
        Assert.Equal(blocks, NzbPolicy.RecoveryBlocks(name));

    [Theory]
    [InlineData("Film.part1.rar", true)]
    [InlineData("Film.part001.rar", true)]
    [InlineData("Film.part02.rar", false)]
    [InlineData("Film.rar", true)]
    [InlineData("Film.r00", false)]
    [InlineData("Film.7z", true)]
    [InlineData("Film.7z.001", true)]
    [InlineData("Film.7z.002", false)]
    [InlineData("Film.zip", true)]
    [InlineData("Film.z01", false)]
    public void An_archive_is_opened_from_its_first_volume(string name, bool first) =>
        Assert.Equal(first, NzbPolicy.IsFirstVolume(name));

    [Fact]
    public void The_recovery_volumes_are_not_fetched_until_a_verification_asks_for_them()
    {
        var release = Release("Film.part1.rar", "Film.part2.rar", "Film.nfo", "Film.par2", "Film.vol0+1.par2", "Film.vol1+2.par2");

        var wanted = release.FetchSet(UsenetToolAvailability.All, new HashSet<string>()).Select(f => f.Name);

        Assert.Equal(["Film.part1.rar", "Film.part2.rar", "Film.par2"], wanted);
        Assert.Contains("Film.vol1+2.par2", release.FetchSet(UsenetToolAvailability.All, new HashSet<string> { "Film.vol1+2.par2" }).Select(f => f.Name));
    }

    [Fact]
    public void Without_par2_on_this_server_no_par2_file_is_fetched_and_no_hole_can_be_filled()
    {
        var release = Release("Film.mkv", "Film.par2", "Film.vol0+1.par2");
        var tools = new UsenetToolAvailability(Par2: false, Unar: true, Lsar: true);

        Assert.Equal(["Film.mkv"], release.FetchSet(tools, new HashSet<string> { "Film.vol0+1.par2" }).Select(f => f.Name));
        Assert.False(release.CanRepair(tools));
        Assert.False(release.NeedsFinishing(tools));
        Assert.True(release.NeedsFinishing(UsenetToolAvailability.All));
    }

    [Fact]
    public void A_release_with_nothing_to_import_is_refused()
    {
        var release = Release("Film.nfo", "Film.par2", "Film.vol0+1.par2");

        Assert.Equal(NzbPolicy.NoVideo, release.Refusal(new UsenetOptions(), UsenetToolAvailability.All));
    }

    [Fact]
    public void A_video_release_needs_no_unpacking_program()
    {
        var release = Release("Film.mkv", "Film.par2");

        Assert.Null(release.Refusal(new UsenetOptions(), UsenetToolAvailability.None));
    }

    [Fact]
    public void Recovery_is_chosen_to_cover_the_need_with_the_fewest_blocks()
    {
        var release = Release("Film.rar", "Film.par2", "Film.vol0+1.par2", "Film.vol1+2.par2", "Film.vol3+4.par2", "Film.vol7+8.par2");

        Assert.Equal(["Film.vol1+2.par2"], Names(release.ChooseRecovery(2, new HashSet<string>())));
        Assert.Equal(["Film.vol0+1.par2", "Film.vol3+4.par2"], Names(release.ChooseRecovery(5, new HashSet<string>())));
        Assert.Equal(["Film.vol7+8.par2"], Names(release.ChooseRecovery(8, new HashSet<string>())));
    }

    [Fact]
    public void Recovery_already_fetched_is_not_chosen_again_and_nothing_left_is_nothing_to_fetch()
    {
        var release = Release("Film.rar", "Film.par2", "Film.vol0+1.par2", "Film.vol1+2.par2");
        var all = new HashSet<string> { "Film.vol0+1.par2", "Film.vol1+2.par2" };

        Assert.Equal(["Film.vol0+1.par2"], Names(release.ChooseRecovery(1, new HashSet<string> { "Film.vol1+2.par2" })));
        Assert.Empty(release.ChooseRecovery(1, all));
    }

    [Fact]
    public void Recovery_that_cannot_cover_the_need_is_all_of_what_is_left()
    {
        var release = Release("Film.rar", "Film.par2", "Film.vol0+1.par2", "Film.vol1+2.par2");

        Assert.Equal(["Film.vol0+1.par2", "Film.vol1+2.par2"], Names(release.ChooseRecovery(10, new HashSet<string>())));
        Assert.Equal(3, release.KnownRecoveryBlocks);
    }

    [Fact]
    public void A_release_whose_index_was_never_posted_is_verified_from_its_smallest_recovery_volume()
    {
        var release = Release("Film.rar", "Film.vol0+1.par2", "Film.vol1+2.par2");

        Assert.Equal("Film.vol0+1.par2", release.Index!.Name);
        Assert.Equal(["Film.vol1+2.par2"], Names(release.Recovery));
    }

    [Fact]
    public void A_second_recovery_set_is_not_mixed_into_the_first()
    {
        var release = Release("Film.rar", "Film.par2", "Film.vol0+1.par2", "Sample.par2", "Sample.vol0+1.par2");

        Assert.Equal("Film.par2", release.Index!.Name);
        Assert.Equal(["Film.vol0+1.par2"], Names(release.Recovery));
    }

    [Fact]
    public void The_unrepairable_reason_says_how_many_blocks_are_missing_and_how_many_the_release_carries()
    {
        var release = Release("Film.rar", "Film.par2", "Film.vol0+1.par2", "Film.vol1+2.par2", "Film.vol3+4.par2");

        Assert.Equal(
            "40 blocks of this release are missing or damaged, and it carries 7 recovery blocks, so par2 cannot repair it.",
            UsenetPostProcessor.Unrepairable(40, release, new HashSet<string>()));
        // After some recovery, both numbers are what is still short and what is still left.
        Assert.Equal(
            "After 1 recovery file, par2 still needs 9 more blocks, and the recovery files left hold 5, so par2 cannot repair it.",
            UsenetPostProcessor.Unrepairable(9, release, new HashSet<string> { "Film.vol1+2.par2" }));
        Assert.Equal(
            "After 3 recovery files, par2 still needs 1 more block, and the release carries no more recovery data, so par2 cannot repair it.",
            UsenetPostProcessor.Unrepairable(1, release, new HashSet<string> { "Film.vol0+1.par2", "Film.vol1+2.par2", "Film.vol3+4.par2" }));
    }

    [Fact]
    public void A_numbered_set_is_opened_from_its_lowest_piece_whether_it_counts_from_zero_or_one()
    {
        Assert.Equal(
            ["Film.part1.rar", "Film.7z.000", "Other.001"],
            NzbPolicy.FirstVolumes(["Film.7z.001", "Film.7z.000", "Film.7z.002", "Film.part1.rar", "Film.part2.rar", "Other.002", "Other.001"]));
    }

    [Fact]
    public void A_hostile_nzb_with_tens_of_thousands_of_volumes_is_chosen_from_quickly()
    {
        var names = new List<string> { "Film.rar", "Film.par2" };
        names.AddRange(Enumerable.Range(0, 30_000).Select(i => string.Create(CultureInfo.InvariantCulture, $"Film.vol{i}+1.par2")));
        var release = Release([.. names]);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var chosen = release.ChooseRecovery(20_000, new HashSet<string>());

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        Assert.True(chosen.Sum(volume => NzbPolicy.RecoveryBlocks(volume.Name)!.Value) >= 20_000);
    }

    private static string[] Names(IEnumerable<NzbFile> files) => [.. files.Select(f => f.Name)];

    private static UsenetRelease Release(params string[] names)
    {
        var xml = new StringBuilder("<nzb>");
        var id = 0;
        foreach (var name in names)
        {
            id++;
            xml.Append(CultureInfo.InvariantCulture, $"<file subject=\"&quot;{name}&quot; yEnc (1/1)\"><segments><segment bytes=\"{id * 10}\" number=\"1\">{id}@example</segment></segments></file>");
        }

        return UsenetRelease.From(NzbDocumentParser.Parse(xml.Append("</nzb>").ToString()));
    }
}
