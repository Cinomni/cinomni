using Cinomni.Downloads.Usenet;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// An archive is judged from lsar's listing before a byte is extracted. The entries below are shaped
/// the way lsar 1.10.1 lists real archives: a RAR 5 release, an encrypted one, and zip files crafted to
/// carry a traversal, an absolute path, a link and a compression bomb.
/// </summary>
public sealed class ArchiveListingTests
{
    private static readonly UnpackBound Roomy = new(10L * 1024 * 1024 * 1024, LimitedByDisk: false);

    [Fact]
    public void A_release_archive_holding_its_video_is_accepted_with_its_size()
    {
        var verdict = ArchiveListing.Judge(Listing("""{"XADFileName":"Film.mkv","XADFileSize":3145728,"XADCompressedSize":3145728,"XADIsSolid":0,"XADIndex":0}"""), Roomy);

        Assert.True(verdict.Accepted);
        Assert.Equal(3145728, verdict.UnpackedBytes);
        Assert.Equal(1, verdict.VideoEntries);
    }

    [Fact]
    public void Folders_and_small_files_beside_the_video_are_accepted()
    {
        var verdict = ArchiveListing.Judge(Listing(
            """{"XADFileName":"Film","XADIsDirectory":1}""",
            """{"XADFileName":"Film/Film.mkv","XADFileSize":100}""",
            """{"XADFileName":"Film/Film.nfo","XADFileSize":10}"""), Roomy);

        Assert.True(verdict.Accepted);
        Assert.Equal(110, verdict.UnpackedBytes);
        Assert.Equal(3, verdict.Entries);
    }

    [Theory]
    [InlineData("../evil.mkv")]
    [InlineData("Film/../../evil.mkv")]
    [InlineData("/tmp/abs.mkv")]
    [InlineData("\\\\server\\share\\evil.mkv")]
    [InlineData("C:\\evil.mkv")]
    [InlineData("C:evil.mkv")]
    public void A_name_outside_the_archive_folder_refuses_the_archive(string name) =>
        Assert.Equal(ArchiveListing.Escapes, ArchiveListing.Judge(Listing(Entry(name)), Roomy).Refusal);

    [Fact]
    public void A_link_refuses_the_archive()
    {
        // lsar's own flag, as it lists a zip whose entry is a symbolic link.
        Assert.Equal(ArchiveListing.HoldsLink, Judge("""{"XADFileName":"link.mkv","XADFileSize":11,"XADIsLink":1,"XADPosixPermissions":41471}"""));
        // The same link known only by its file mode, or by a destination.
        Assert.Equal(ArchiveListing.HoldsLink, Judge("""{"XADFileName":"link.mkv","XADFileSize":11,"XADPosixPermissions":41471}"""));
        Assert.Equal(ArchiveListing.HoldsLink, Judge("""{"XADFileName":"link.mkv","XADFileSize":11,"XADLinkDestination":"/etc/passwd"}"""));
        Assert.Equal(ArchiveListing.HoldsLink, Judge("""{"XADFileName":"hard.mkv","XADFileSize":11,"XADIsHardLink":1}"""));
    }

    [Theory]
    [InlineData("""{"XADFileName":"tty","XADFileSize":0,"XADIsCharacterDevice":1}""")]
    [InlineData("""{"XADFileName":"sda","XADFileSize":0,"XADIsBlockDevice":1}""")]
    [InlineData("""{"XADFileName":"pipe","XADFileSize":0,"XADIsFIFO":1}""")]
    [InlineData("""{"XADFileName":"tty","XADFileSize":0,"XADPosixPermissions":8630}""")]
    public void A_device_or_a_pipe_refuses_the_archive(string entry) =>
        Assert.Equal(ArchiveListing.HoldsDevice, Judge(entry));

    [Fact]
    public void An_encrypted_entry_or_archive_refuses_it()
    {
        Assert.Equal(ArchiveListing.Encrypted, Judge("""{"XADFileName":"Film.mkv","XADFileSize":3145728,"XADIsEncrypted":1}"""));

        var archiveFlag = """{"lsarFormatVersion":2,"lsarContents":[{"XADFileName":"Film.mkv","XADFileSize":1}],"lsarProperties":{"XADIsEncrypted":1}}""";
        Assert.Equal(ArchiveListing.Encrypted, ArchiveListing.Judge(archiveFlag, Roomy).Refusal);
    }

    [Fact]
    public void An_unknown_flag_refuses_the_archive_rather_than_being_guessed_at() =>
        Assert.Equal(ArchiveListing.Unreadable, Judge("""{"XADFileName":"Film.mkv","XADFileSize":1,"XADIsCorrupted":1}"""));

    [Fact]
    public void An_entry_that_does_not_state_its_size_refuses_the_archive() =>
        Assert.Equal(ArchiveListing.NoSize, Judge("""{"XADFileName":"Film.mkv"}"""));

    [Fact]
    public void An_archive_with_more_entries_than_allowed_is_refused()
    {
        var entries = Enumerable.Range(0, ArchiveListing.MaxEntries + 1).Select(i => Entry($"f{i}.mkv")).ToArray();

        Assert.Equal(ArchiveListing.TooManyEntries, ArchiveListing.Judge(Listing(entries), Roomy).Refusal);
    }

    [Fact]
    public void A_bomb_that_would_unpack_past_its_bound_is_refused_with_the_numbers()
    {
        // A 200 KB zip of zeroes stating 200 MB, as lsar listed one.
        var bound = UnpackBound.For(packedBytes: 203954, freeBytes: null);

        var verdict = ArchiveListing.Judge(Listing("""{"XADFileName":"big.mkv","XADFileSize":209715200,"XADCompressedSize":203842}"""), bound);

        Assert.Equal("The archive would unpack to 200 MB, more than the 64.4 MB allowed for it (twice its packed size), so it was not unpacked.", verdict.Refusal);
    }

    [Fact]
    public void An_archive_the_disk_has_no_room_for_is_refused_saying_so()
    {
        var bound = UnpackBound.For(packedBytes: 8L << 30, freeBytes: (2L << 30) + UnpackBound.DiskReserve);

        var verdict = ArchiveListing.Judge(Listing("""{"XADFileName":"Film.mkv","XADFileSize":4294967296}"""), bound);

        Assert.True(bound.LimitedByDisk);
        Assert.Equal("The archive would unpack to 4 GB, and the disk has room for 2 GB beside what it keeps free, so it was not unpacked.", verdict.Refusal);
    }

    [Fact]
    public void An_archive_without_a_video_is_refused() =>
        Assert.Equal(ArchiveListing.NoVideo, Judge("""{"XADFileName":"Film.nfo","XADFileSize":10}""", """{"XADFileName":"inner.rar","XADFileSize":10}"""));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"lsarFormatVersion":2,"lsarContents":[This archive requires a password to unpack.""")]
    [InlineData("""{"lsarContents":{}}""")]
    [InlineData("""{"lsarContents":[42]}""")]
    [InlineData("""{"lsarContents":[{"XADFileSize":1}]}""")]
    public void A_listing_that_does_not_read_as_one_is_refused(string json) =>
        Assert.Equal(ArchiveListing.Unreadable, ArchiveListing.Judge(json, Roomy).Refusal);

    [Fact]
    public void The_bound_is_twice_the_packed_size_with_room_for_small_files_and_never_past_the_disk()
    {
        Assert.Equal((2L * 1000) + UnpackBound.Slack, UnpackBound.For(1000, null).Bytes);
        Assert.False(UnpackBound.For(1000, freeBytes: 100L << 30).LimitedByDisk);
        Assert.Equal(0, UnpackBound.For(1L << 30, freeBytes: 1024).Bytes);
        Assert.Equal(long.MaxValue, UnpackBound.For(long.MaxValue, null).Bytes);
    }

    private static string Judge(params string[] entries) => ArchiveListing.Judge(Listing(entries), Roomy).Refusal!;

    private static string Entry(string name) => $"{{\"XADFileName\":{System.Text.Json.JsonSerializer.Serialize(name)},\"XADFileSize\":1}}";

    private static string Listing(params string[] entries) =>
        $"{{\"lsarFormatVersion\":2,\"lsarContents\":[{string.Join(",", entries)}],\"lsarEncoding\":\"windows-1252\",\"lsarFormatName\":\"RAR 5\",\"lsarProperties\":{{\"XADArchiveName\":\"rel.part1.rar\"}}}}";
}
