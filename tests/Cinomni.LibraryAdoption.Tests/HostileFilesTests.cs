using System.Runtime.InteropServices;
using System.Text;
using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A folder is somebody else's: whatever is in it, the scan ends, says what it could not use, and the rest
/// of the folder is read all the same.
/// </summary>
public sealed class HostileFilesTests : IAsyncLifetime
{
    private const string Good = "zz last/Copper Sky (2011).mkv";

    private LibraryLab _lab = null!;
    private Guid _folder;
    private byte[]? _rawPath;

    public async Task InitializeAsync()
    {
        _lab = await LibraryLab.OpenAsync("cinomni_test_adoption_hostile", options =>
        {
            options.MaxDepth = 6;
            options.MaxPathBytes = 600;
        });
        _lab.Films.Add("103", "Copper Sky", 2011);
        // Read last, so that it is only there when nothing before it stopped the scan.
        _lab.Media.Video(Good);
        _folder = await _lab.AddFolderAsync();
    }

    public async Task DisposeAsync()
    {
        if (_rawPath is not null)
        {
            Assert.Equal(0, Unlink(_rawPath));
        }

        await _lab.DisposeAsync();
    }

    [Fact]
    public async Task No_name_stops_a_scan()
    {
        string[] names =
        [
            "a\nb\tc (2011).mkv",
            "-rf (2011).mkv",
            "$(reboot) `id` ; drop table (2011).mkv",
            "%s%s%n {0} (2011).mkv",
            "\u202Egnp.mkv (2011).mkv",
            "\uD83C\uDFAC (2011).mkv",
            "((((((((((((((((((((((((((((((.mkv",
            "S" + new string('0', 200) + "E1.mkv",
            new string('.', 120) + ".mkv",
            string.Concat(Enumerable.Repeat("S01E01", 40)) + ".mkv",
            string.Concat(Enumerable.Repeat("a-", 120)) + ".mkv",
            "S01E0001-E99999.mkv",
            "\\..\\..\\windows (2011).mkv",
        ];
        foreach (var name in names)
        {
            _lab.Media.Video(name);
        }

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, null), (scan.State, scan.Reason));
        // The name of nothing but dots is a hidden file; every other one is on record under its own name.
        var files = await _lab.FilesAsync(_folder);
        Assert.Equal(names.Where(name => !name.StartsWith('.')).Append(Good).Order(StringComparer.Ordinal), files.Select(file => file.RelativePath).Order(StringComparer.Ordinal));
        Assert.Equal(LibraryFileState.Matched, (await _lab.FileAsync(Good)).State);
        await _lab.AdoptEverythingAsync(_folder);
        await _lab.AssertNothingBrokeAsync();
        Assert.Equal(files.Count, (await _lab.ScanAsync(_folder)).Unchanged);
    }

    [Fact]
    public async Task A_name_that_is_not_text_and_a_path_that_is_too_long_are_reported()
    {
        CreateWithRawName("broken \xFF\xFE name (2011).mkv");
        var deep = string.Join('/', Enumerable.Repeat(new string('x', 120), 5));
        _lab.Media.Video($"{deep}/film (2011).mkv");
        _lab.Media.Video("1/2/3/4/5/6/7/8/too deep (2011).mkv");

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, 2), (scan.State, scan.Failed));
        var failed = (await _lab.FilesAsync(_folder)).Where(file => file.State == LibraryFileState.Failed).ToList();
        Assert.Equal([LibraryReasons.PathTooLong, LibraryReasons.UnreadableName], failed.Select(file => file.Reason).Order(StringComparer.Ordinal));
        Assert.All(failed, file => Assert.NotNull(file.Detail));
        Assert.Equal(LibraryFileState.Matched, (await _lab.FileAsync(Good)).State);

        // They are said once, not once per scan.
        var again = await _lab.ScanAsync(_folder);
        Assert.Equal((LibraryScanState.Completed, 0, 0), (again.State, again.New, again.Missing));
        Assert.Equal(failed.Select(file => file.Version), (await _lab.FilesAsync(_folder)).Where(file => file.State == LibraryFileState.Failed).Select(file => file.Version));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_or_is_no_video_fails_by_itself_and_recovers()
    {
        _lab.Media.Write("text (2011).mkv", new string('x', 500));
        _lab.Media.Write("song (2011).mkv", "audio only\n" + new string('x', 500));
        var locked = _lab.Media.Video("locked (2011).mkv");
        File.SetUnixFileMode(locked, UnixFileMode.None);

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal((LibraryScanState.Completed, 3, 1), (scan.State, scan.Failed, scan.Matched));
        Assert.Equal((LibraryFileState.Failed, LibraryReasons.NotVideo), await StateOfAsync("song (2011).mkv"));
        Assert.Equal((LibraryFileState.Failed, LibraryReasons.ProbeFailed), await StateOfAsync("text (2011).mkv"));
        Assert.Equal((LibraryFileState.Failed, LibraryReasons.NotReadable), await StateOfAsync("locked (2011).mkv"));

        // Neither is read again while it stays as it is, except the one a person may have unlocked.
        File.SetUnixFileMode(locked, UnixFileMode.UserRead);
        _lab.Films.Add("900", "Locked", 2011);
        _lab.Probe.Forget();
        await _lab.ScanAsync(_folder);
        Assert.Equal([locked], _lab.Probe.Asked);
        Assert.Equal((LibraryFileState.Matched, null), await StateOfAsync("locked (2011).mkv"));
        Assert.Equal((LibraryFileState.Failed, LibraryReasons.ProbeFailed), await StateOfAsync("text (2011).mkv"));
    }

    [Theory]
    [InlineData(MediaProbeOutcome.TimedOut, LibraryReasons.ProbeTimedOut)]
    [InlineData(MediaProbeOutcome.Unavailable, LibraryReasons.ProbeUnavailable)]
    public async Task An_analyser_that_does_not_work_is_not_the_fault_of_the_file(MediaProbeOutcome outcome, string reason)
    {
        _lab.Probe.Fails = outcome;
        await _lab.ScanAsync(_folder);
        Assert.Equal((LibraryFileState.Failed, reason), await StateOfAsync(Good));

        _lab.Probe.Fails = null;
        await _lab.ScanAsync(_folder);
        Assert.Equal((LibraryFileState.Matched, null), await StateOfAsync(Good));
    }

    [Fact]
    public async Task What_is_not_media_is_counted_and_not_listed()
    {
        string[] skipped =
        [
            "Copper Sky (2011)/sample.mkv",
            "Copper Sky (2011)/copper-sky-sample.mkv",
            "Copper Sky (2011)/Copper Sky-trailer.mkv",
            "Copper Sky (2011)/.hidden.mkv",
            "Copper Sky (2011)/copper sky.mkv.part",
            "Copper Sky (2011)/copper sky.mkv.!qB",
            "Copper Sky (2011)/cover.jpg",
            "Copper Sky (2011)/notes.txt",
        ];
        foreach (var path in skipped)
        {
            _lab.Media.Video(path);
        }

        _lab.Media.Write("Copper Sky (2011)/tiny.mkv", "small");
        _lab.Media.Video("Copper Sky (2011)/Extras/Interview with the director.mkv");
        _lab.Media.Video("Copper Sky (2011)/Trailers/one.mkv");
        _lab.Media.Video(".Trash-1000/deleted.mkv");

        var scan = await _lab.ScanAsync(_folder);

        Assert.Equal([Good], (await _lab.FilesAsync(_folder)).Select(file => file.RelativePath));
        Assert.Equal((1, 0), (scan.Seen, scan.Failed));
        Assert.InRange(scan.Skipped, skipped.Length + 1, skipped.Length + 4);
    }

    private async Task<(LibraryFileState State, string? Reason)> StateOfAsync(string path)
    {
        var file = await _lab.FileAsync(path);
        return (file.State, file.Reason);
    }

    /// <summary>
    /// Makes a file whose name is these bytes, one per character. .NET can neither name it nor delete it,
    /// which is the point; the C library can.
    /// </summary>
    private void CreateWithRawName(string name)
    {
        _rawPath = [.. Encoding.UTF8.GetBytes(_lab.Media.Root + "/"), .. Encoding.Latin1.GetBytes(name), 0];
        var descriptor = Creat(_rawPath, 0x1A4);
        Assert.True(descriptor >= 0);
        var content = Encoding.UTF8.GetBytes("video seconds=6000 height=1080\n" + new string('x', 400));
        Assert.Equal(content.Length, Write(descriptor, content, content.Length));
        Assert.Equal(0, Close(descriptor));
    }

    [DllImport("libc", EntryPoint = "creat")]
    private static extern int Creat(byte[] path, uint mode);

    [DllImport("libc", EntryPoint = "unlink")]
    private static extern int Unlink(byte[] path);

    [DllImport("libc", EntryPoint = "write")]
    private static extern nint Write(int descriptor, byte[] content, nint count);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int descriptor);
}
