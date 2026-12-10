using System.Buffers.Binary;
using System.Text;
using Cinomni.Downloads.Usenet;
using static Cinomni.Downloads.Tests.FakeUsenetTools;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// What par2cmdline 0.8.1 prints, as it printed it on a real release (verify and repair, <c>-q</c>), read
/// into a verdict; and the names a recovery set describes, read from its packets before a repair may
/// write any of them.
/// </summary>
public sealed class Par2ReportTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var file in _files)
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_whole_release_is_intact() =>
        Assert.Equal(ParityVerdict.Intact, Par2Report.FromVerify(Intact()).Verdict);

    [Fact]
    public void A_release_short_of_blocks_says_how_many_it_needs()
    {
        var report = Par2Report.FromVerify(NeedsBlocks(4));

        Assert.Equal(ParityVerdict.NeedsMoreBlocks, report.Verdict);
        Assert.Equal(4, report.NeededBlocks);
        Assert.Equal(1, report.DamagedFiles);
    }

    [Fact]
    public void A_file_that_never_arrived_is_counted_as_missing()
    {
        var run = Ran(2, "Loading \"rel.par2\".\nTarget: \"rel.part2.rar\" - missing.\nTarget: \"rel.part1.rar\" - found.\n\n"
            + "Repair is required.\nRepair is not possible.\nYou need 16 more recovery blocks to be able to repair.\n");

        var report = Par2Report.FromVerify(run);

        Assert.Equal(16, report.NeededBlocks);
        Assert.Equal(1, report.MissingFiles);
    }

    [Fact]
    public void A_release_with_enough_recovery_on_disk_is_repairable() =>
        Assert.Equal(ParityVerdict.Repairable, Par2Report.FromVerify(Repairable()).Verdict);

    [Fact]
    public void A_repair_that_completes_is_repaired() =>
        Assert.Equal(ParityVerdict.Repaired, Par2Report.FromRepair(Repaired()).Verdict);

    [Theory]
    [InlineData(3, "failed to set the main par file")]
    [InlineData(4, "Main packet not found.")]
    [InlineData(5, "Repair Failed.")]
    [InlineData(2, "Repair is not possible.")]
    public void Anything_else_par2_says_is_unusable(int exitCode, string output) =>
        Assert.Equal(ParityVerdict.Unusable, Par2Report.FromVerify(Ran(exitCode, output)).Verdict);

    [Fact]
    public void A_par2_that_did_not_run_to_its_end_is_unusable()
    {
        Assert.Equal(ParityVerdict.Unusable, Par2Report.FromVerify(ToolRun.NotLaunched).Verdict);
        Assert.Equal(ParityVerdict.Unusable, Par2Report.FromRepair(new ToolRun(true, true, false, null, "", false, "")).Verdict);
    }

    [Fact]
    public void Repair_says_par2_is_repairable_only_from_a_verification() =>
        Assert.Equal(ParityVerdict.Unusable, Par2Report.FromRepair(Ran(1, "Repair is possible.")).Verdict);

    [Theory]
    [InlineData("Target: \"Film.part1.rar\" - found.", true)]
    [InlineData("Target: \"Film.part1.rar\" - damaged. Found 12 of 16 data blocks.", true)]
    [InlineData("Target: \"Film.part1.rar\" - missing.", true)]
    [InlineData("Target: \"../../etc/cron.d/x\" - missing.", false)]
    [InlineData("Target: \"sub/Film.mkv\" - found.", false)]
    [InlineData("Target: \"C:evil\" - missing.", false)]
    [InlineData("Target: \"half a name", false)]
    [InlineData("Loading \"Film.par2\".", true)]
    public void Only_plain_file_names_are_believed_from_the_target_lines(string line, bool plain) =>
        Assert.Equal(plain, Par2Report.NamesOnlyPlainFiles("Loading \"x.par2\".\n" + line + "\nRepair complete.\n"));

    [Fact]
    public async Task A_recovery_set_naming_only_plain_files_is_safe_to_repair()
    {
        var path = Write(Packet("Film.part1.rar"), Packet("Film.part2.rar"));

        Assert.Null(await ParityNames.FirstUnsafeNameAsync([path], CancellationToken.None));
    }

    [Theory]
    [InlineData("../outside.mkv")]
    [InlineData("/etc/passwd")]
    [InlineData("sub\\dir.mkv")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(".cinomni-usenet-unpacked")]
    [InlineData(".cinomni-usenet-recovery")]
    [InlineData(".hidden.mkv")]
    [InlineData("release.nzb")]
    [InlineData("RELEASE.NZB")]
    public async Task A_recovery_set_naming_a_path_or_a_file_of_the_module_is_not_repaired(string name)
    {
        var path = Write(Packet("Film.part1.rar"), Packet(name));

        Assert.Equal(name, await ParityNames.FirstUnsafeNameAsync([path], CancellationToken.None));
    }

    [Fact]
    public async Task A_description_packet_is_found_wherever_it_sits_in_a_large_file()
    {
        // Past the reader's first window, and split across its boundary, inside a volume of recovery data.
        var filler = new byte[(1 << 20) - 30];
        Random.Shared.NextBytes(filler);
        var path = Write(filler, Packet("Film.rar"), new byte[5000], Packet("../../escape"));

        Assert.Equal("../../escape", await ParityNames.FirstUnsafeNameAsync([path], CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task A_description_packet_whose_magic_straddles_a_window_is_still_read(int before)
    {
        // The reader works in windows of 1 MiB and keeps the bytes past each window for the next. A magic
        // that starts a few bytes before a window ends must be seen by one of them, at the first window
        // and at the second.
        const int window = 1 << 20;
        foreach (var boundary in new[] { window, 2 * window })
        {
            var filler = new byte[boundary - before];
            var path = Write(filler, Packet("../../escape"), new byte[4096]);

            Assert.Equal("../../escape", await ParityNames.FirstUnsafeNameAsync([path], CancellationToken.None));
        }
    }

    [Fact]
    public async Task A_name_that_is_not_text_is_not_vouched_for()
    {
        var path = Write(Packet([0x46, 0xFF, 0xFE, 0x2E, 0x6D]));

        Assert.NotNull(await ParityNames.FirstUnsafeNameAsync([path], CancellationToken.None));
    }

    /// <summary>A file description packet as the PAR 2.0 specification lays it out, its name padded to four bytes.</summary>
    private static byte[] Packet(string name) => Packet(Encoding.UTF8.GetBytes(name));

    private static byte[] Packet(byte[] name)
    {
        var padded = (name.Length + 3) / 4 * 4;
        var packet = new byte[64 + 56 + padded];
        "PAR2\0PKT"u8.CopyTo(packet);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
        "PAR 2.0\0FileDesc"u8.CopyTo(packet.AsSpan(48));
        name.CopyTo(packet.AsSpan(64 + 56));
        return packet;
    }

    private string Write(params byte[][] chunks)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cinomni-par2-{Guid.NewGuid():N}.par2");
        _files.Add(path);
        using var file = File.Create(path);
        foreach (var chunk in chunks)
        {
            file.Write(chunk);
        }

        return path;
    }
}
