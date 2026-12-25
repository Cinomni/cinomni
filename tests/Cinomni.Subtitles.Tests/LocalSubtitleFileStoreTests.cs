using System.Text;
using Cinomni.Subtitles.Contracts;
using Cinomni.Subtitles.Files;

namespace Cinomni.Subtitles.Tests;

/// <summary>
/// The production file store against a real directory, for the guarantees a fake cannot show: neither a
/// download nor a synchronized copy ever lands on a file that is already there, and removing a copy never
/// reaches a file this module did not write or one in another directory.
/// </summary>
public sealed class LocalSubtitleFileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cinomni-subtitle-store", Guid.NewGuid().ToString("N"));
    private readonly LocalSubtitleFileStore _store = new();

    public LocalSubtitleFileStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_download_lands_whole_under_the_name_of_its_video_and_language()
    {
        var landed = await DownloadAsync("downloaded");

        Assert.Equal(Path.Combine(_root, "Movie.en.srt"), landed);
        Assert.Equal("downloaded", File.ReadAllText(landed!));
        Assert.Equal([landed], Directory.EnumerateFiles(_root));
    }

    [Fact]
    public async Task A_download_leaves_a_file_that_has_its_name_exactly_as_it_was()
    {
        // Arrange
        var theirs = Write("Movie.en.srt", "corrected by hand");
        var written = File.GetLastWriteTimeUtc(theirs);

        // Act
        var landed = await DownloadAsync("downloaded");

        // Assert
        Assert.Null(landed);
        Assert.Equal("corrected by hand", File.ReadAllText(theirs));
        Assert.Equal(written, File.GetLastWriteTimeUtc(theirs));
        Assert.Equal([theirs], Directory.EnumerateFiles(_root));
    }

    [Fact]
    public async Task A_download_is_already_there_only_when_the_file_holds_exactly_that()
    {
        // Arrange — written, and the process stopped before anything was recorded.
        var first = await DownloadAsync("downloaded");

        // Act
        var again = await DownloadAsync("downloaded");
        var longer = await DownloadAsync("downloaded, and more");

        // Assert
        Assert.Equal(first, again);
        Assert.Null(longer);
        Assert.Equal("downloaded", File.ReadAllText(first!));
    }

    [Fact]
    public async Task A_download_is_never_written_through_a_link()
    {
        // Arrange — one that leads somewhere, and one that leads nowhere yet.
        var target = Write("elsewhere.txt", "not a subtitle");
        File.CreateSymbolicLink(Path.Combine(_root, "Movie.en.srt"), target);
        var missing = Path.Combine(_root, "missing.txt");
        File.CreateSymbolicLink(Path.Combine(_root, "Movie.es.srt"), missing);

        // Act
        var english = await DownloadAsync("not a subtitle");
        var spanish = await DownloadAsync("downloaded", "es");

        // Assert
        Assert.Null(english);
        Assert.Null(spanish);
        Assert.Equal("not a subtitle", File.ReadAllText(target));
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task A_copy_lands_beside_the_original_and_leaves_a_households_own_synced_file_alone()
    {
        // Arrange — the household already keeps a ".synced" file of its own, and a previous copy is playing.
        var original = Write("Movie.en.srt", "original");
        var theirs = Write("Movie.en.synced.srt", "theirs");
        var playing = await _store.WriteSyncedAsync(original, Encoding.UTF8.GetBytes("first pass"));

        // Act
        var copy = await _store.WriteSyncedAsync(original, Encoding.UTF8.GetBytes("second pass"));

        // Assert
        Assert.Equal(Path.GetDirectoryName(original), Path.GetDirectoryName(copy));
        Assert.NotEqual(playing, copy);
        Assert.Equal("theirs", File.ReadAllText(theirs));
        Assert.Equal("first pass", File.ReadAllText(playing));
        Assert.Equal("second pass", File.ReadAllText(copy));
        Assert.Equal("original", File.ReadAllText(original));
        Assert.DoesNotContain(Directory.EnumerateFiles(_root), f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removing_a_copy_refuses_anything_not_named_as_ours_or_not_beside_the_original()
    {
        // Arrange
        var original = Write("Movie.en.srt", "original");
        var theirs = Write("Movie.en.synced.srt", "theirs");
        var elsewhere = Path.Combine(_root, "other");
        Directory.CreateDirectory(elsewhere);
        var foreign = Path.Combine(elsewhere, Path.GetFileName(await _store.WriteSyncedAsync(original, [1])));
        File.WriteAllText(foreign, "not beside the original");
        var ours = await _store.WriteSyncedAsync(original, [2]);

        // Act
        await _store.DeleteSyncedAsync(theirs, original);
        await _store.DeleteSyncedAsync(original, original);
        await _store.DeleteSyncedAsync(foreign, original);
        await _store.DeleteSyncedAsync(ours, original);

        // Assert
        Assert.True(File.Exists(theirs));
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(foreign));
        Assert.False(File.Exists(ours));
    }

    [Fact]
    public async Task A_read_stops_at_the_cap_and_an_oversized_file_reads_as_nothing()
    {
        var small = Write("Small.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
        var big = Path.Combine(_root, "Big.en.srt");
        await File.WriteAllBytesAsync(big, new byte[(8 * 1024 * 1024) + 1]);

        Assert.NotNull(await _store.ReadAsync(small));
        Assert.Null(await _store.ReadAsync(big));
        Assert.Null(await _store.ReadAsync(Path.Combine(_root, "Missing.en.srt")));
    }

    private Task<string?> DownloadAsync(string content, string language = "en") => _store.WriteAsync(
        Path.Combine(_root, "Movie.mkv"), language, forced: false, hearingImpaired: false,
        SubtitleFormat.Srt, Encoding.UTF8.GetBytes(content))!;

    private string Write(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }
}
