using Cinomni.Import.Application;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Import.Tests;

/// <summary>
/// What the recycle folder tool may touch and what it must leave alone. A purge deletes files, so most
/// of these are about the files that must survive it: the rest of the library, a link out of the folder,
/// and a folder that is itself a link.
/// </summary>
public sealed class RecycleFolderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<string, DateTimeOffset?> _movedAt = [];
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("cinomni-recycle-");

    private string Library => Path.Combine(_sandbox.FullName, "library");

    private string Recycle => Path.Combine(Library, ".recycle");

    public RecycleFolderTests() => Directory.CreateDirectory(Library);

    public void Dispose()
    {
        try
        {
            _sandbox.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void A_library_with_no_recycle_folder_has_nothing_to_show_or_remove()
    {
        var folder = Create();

        var summary = folder.Summarize();

        Assert.False(summary.Present);
        Assert.Equal(0, summary.Files);
        Assert.Equal(new RecyclePurgeResult(0, 0, 0), folder.Purge(0));
    }

    [Fact]
    public void One_walk_gives_the_same_summary_and_preview_as_asking_for_each()
    {
        Put(".recycle/20260101000000-Old Movie.mkv", 100);
        Put(".recycle/Sub/20260601000000-Newer.mkv", 40);
        var folder = Create();

        var (summary, preview) = folder.Inspect(30);

        Assert.Equal(folder.Summarize(), summary);
        Assert.Equal(folder.Preview(30).Files, preview.Files);
        Assert.Equal(folder.Preview(30).Names, preview.Names);
    }

    [Fact]
    public void The_summary_counts_files_and_bytes_and_names_the_oldest_by_the_stamp_in_its_name()
    {
        Put(".recycle/20260101000000-Old Movie.mkv", 100);
        Put(".recycle/Sub/20260601000000-Newer.mkv", 40);

        var summary = Create().Summarize();

        Assert.True(summary.Present);
        Assert.Equal(2, summary.Files);
        Assert.Equal(140, summary.Bytes);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), summary.OldestAt);
    }

    [Fact]
    public void The_preview_lists_names_relative_to_the_folder_oldest_first_and_removes_nothing()
    {
        Put(".recycle/20260601000000-Newer.mkv", 40);
        Put(".recycle/Sub/20260101000000-Old.mkv", 100);
        Put(".recycle/20260614000000-Today.mkv", 5);

        var preview = Create().Preview(olderThanDays: 10);

        Assert.Equal(2, preview.Files);
        Assert.Equal(140, preview.Bytes);
        Assert.False(preview.Truncated);
        Assert.Equal(
            [Path.Combine("Sub", "20260101000000-Old.mkv"), "20260601000000-Newer.mkv"],
            preview.Names.Select(n => n.Name).ToArray());
        Assert.All(preview.Names, n => Assert.DoesNotContain(_sandbox.FullName, n.Name, StringComparison.Ordinal));
        Assert.Equal(3, Directory.EnumerateFiles(Recycle, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void A_purge_removes_only_what_is_older_than_the_window()
    {
        Put(".recycle/20260101000000-Old.mkv", 100);
        Put(".recycle/20260614000000-Recent.mkv", 5);

        var result = Create().Purge(olderThanDays: 30);

        Assert.Equal(new RecyclePurgeResult(1, 100, 0), result);
        Assert.False(File.Exists(Path.Combine(Recycle, "20260101000000-Old.mkv")));
        Assert.True(File.Exists(Path.Combine(Recycle, "20260614000000-Recent.mkv")));
        Assert.Equal(new RecyclePurgeResult(0, 0, 0), Create().Purge(30));
    }

    [Fact]
    public void A_file_with_no_stamp_is_aged_by_when_it_was_last_written()
    {
        var path = Put(".recycle/no-stamp.mkv", 10);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddDays(-90));

        Assert.Equal(1, Create().Purge(30).Removed);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Zero_days_empties_the_folder_but_never_a_directory()
    {
        Put(".recycle/20260614000000-Recent.mkv", 5);
        Put(".recycle/Sub/20260614000000-Nested.mkv", 5);

        var result = Create().Purge(0);

        Assert.Equal(2, result.Removed);
        Assert.True(Directory.Exists(Path.Combine(Recycle, "Sub")));
    }

    [Fact]
    public void A_purge_never_touches_the_rest_of_the_library()
    {
        Put(".recycle/20200101000000-Old.mkv", 1);
        var movie = Put("Movies/Keep (2020)/Keep (2020).mkv", 50);
        var sibling = Put(".recycle-not/20200101000000-Old.mkv", 1);
        var stray = Put("20200101000000-Stray.mkv", 1);

        Create().Purge(0);

        Assert.True(File.Exists(movie));
        Assert.True(File.Exists(sibling));
        Assert.True(File.Exists(stray));
    }

    [SymbolicLinkFact]
    public void A_link_inside_the_folder_is_skipped_and_what_it_points_at_survives()
    {
        var outside = Path.Combine(_sandbox.FullName, "outside");
        Directory.CreateDirectory(outside);
        var precious = Path.Combine(outside, "precious.mkv");
        File.WriteAllText(precious, "mine");
        Put(".recycle/20200101000000-Old.mkv", 1);
        File.CreateSymbolicLink(Path.Combine(Recycle, "20200101000000-link.mkv"), precious);
        Directory.CreateSymbolicLink(Path.Combine(Recycle, "dir-link"), outside);

        var result = Create().Purge(0);

        Assert.Equal(1, result.Removed);
        Assert.True(File.Exists(precious));
        Assert.Equal("mine", File.ReadAllText(precious));
    }

    [SymbolicLinkFact]
    public void A_recycle_folder_that_is_itself_a_link_is_left_alone()
    {
        var elsewhere = Path.Combine(_sandbox.FullName, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var file = Path.Combine(elsewhere, "20200101000000-Old.mkv");
        File.WriteAllText(file, "x");
        Directory.CreateSymbolicLink(Recycle, elsewhere);

        var folder = Create();

        Assert.False(folder.Summarize().Present);
        Assert.Equal(new RecyclePurgeResult(0, 0, 0), folder.Purge(0));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(RecycleFolder.MaxDays + 1)]
    public void An_age_outside_the_range_is_refused(int days)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Create().Purge(days));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create().Preview(days));
    }

    private RecycleFolder Create() => new(
        new ImportOptions { LibraryRoot = Library },
        new FixedClock(Now),
        NullLogger<RecycleFolder>.Instance)
    {
        // The disk says that the files of a test were put there now, whatever their name says.
        ChangedAt = _movedAt.GetValueOrDefault,
    };

    private string Put(string relative, int bytes)
    {
        var path = Path.Combine(Library, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
