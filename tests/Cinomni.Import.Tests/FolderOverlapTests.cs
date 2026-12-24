using Cinomni.Import.Files;

namespace Cinomni.Import.Tests;

/// <summary>
/// The one answer to whether two folders share anything on the disk, over real folders and links: it decides
/// both what may be adopted and where nothing may be written.
/// </summary>
public sealed class FolderOverlapTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cinomni-overlap-").FullName;

    public FolderOverlapTests()
    {
        Directory.CreateDirectory(At("media/films/kids"));
        Directory.CreateDirectory(At("data"));
        Directory.CreateSymbolicLink(At("data/link"), At("media/films"));
        Directory.CreateSymbolicLink(At("data/above"), At("media"));
        Directory.CreateSymbolicLink(At("data/chain"), At("data/link"));
        Directory.CreateSymbolicLink(At("data/relative"), "../media/films/kids");
        Directory.CreateSymbolicLink(At("data/unplugged"), At("media/films/not mounted"));
        Directory.CreateSymbolicLink(At("data/loop"), At("data/loop"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("media/films")]
    [InlineData("media/films/")]
    [InlineData("media/films/kids")]
    [InlineData("media/films/not there yet/either")]
    [InlineData("media")]
    [InlineData("")]
    [InlineData("data/../media/./films")]
    [InlineData("data/link")]
    [InlineData("data/link/kids")]
    [InlineData("data/link/not there yet")]
    [InlineData("data/chain")]
    [InlineData("data/relative")]
    [InlineData("data/above")]
    [InlineData("data/above/films/new")]
    [InlineData("data/unplugged")]
    public void The_same_folder_one_in_it_and_one_that_holds_it_overlap_whatever_they_are_called(string other)
    {
        Assert.True(FolderOverlap.Between(At("media/films"), At(other)));
        Assert.True(FolderOverlap.Between(At(other), At("media/films")));
    }

    [Theory]
    [InlineData("media/films-new")]
    [InlineData("media/film")]
    [InlineData("media/series")]
    [InlineData("data")]
    [InlineData("data/films")]
    [InlineData("data/above/films-new")]
    [InlineData("data/loop")]
    public void Neighbours_and_names_that_begin_alike_do_not(string other)
    {
        Assert.False(FolderOverlap.Between(At("media/films"), At(other)));
        Assert.False(FolderOverlap.Between(At(other), At("media/films")));
    }

    [Fact]
    public void The_root_of_the_disk_holds_everything()
    {
        Assert.True(FolderOverlap.Between(Path.GetPathRoot(_root)!, At("media/films")));
        Assert.True(FolderOverlap.Between(At("media/films"), Path.GetPathRoot(_root)!));
    }

    [Fact]
    public void Capital_letters_tell_folders_apart_where_the_disk_does() =>
        Assert.Equal(OperatingSystem.IsWindows(), FolderOverlap.Between(At("media/films"), At("media/FILMS/new")));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_folder_that_is_not_configured_overlaps_nothing(string blank) =>
        Assert.False(FolderOverlap.Between(blank, At("media/films")));

    private string At(string path) => Path.Combine(_root, path);
}
