using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;

namespace Cinomni.Import.Tests;

/// <summary>The states a file of a library folder goes through, and the changes that may never happen.</summary>
public sealed class LibraryFileStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    // Only what was accepted may be in the library, and only what is in it may be corrected there.
    [InlineData(LibraryFileState.Matched, LibraryFileState.Adopting, true)]
    [InlineData(LibraryFileState.Adopting, LibraryFileState.Registered, true)]
    [InlineData(LibraryFileState.Registered, LibraryFileState.Adopting, true)]
    [InlineData(LibraryFileState.Registered, LibraryFileState.Matched, false)]
    [InlineData(LibraryFileState.Registered, LibraryFileState.NeedsReview, false)]
    // A file the library plays does not leave it for being unreadable once.
    [InlineData(LibraryFileState.Registered, LibraryFileState.Failed, false)]
    [InlineData(LibraryFileState.Registered, LibraryFileState.Missing, true)]
    // What was left out is never adopted without being taken back first, nor what is gone or broken.
    [InlineData(LibraryFileState.Ignored, LibraryFileState.Adopting, false)]
    [InlineData(LibraryFileState.Missing, LibraryFileState.Adopting, false)]
    [InlineData(LibraryFileState.Failed, LibraryFileState.Adopting, false)]
    [InlineData(LibraryFileState.Missing, LibraryFileState.Registered, true)]
    [InlineData(LibraryFileState.Adopting, LibraryFileState.Matched, false)]
    public void Every_change_is_allowed_in_one_place(LibraryFileState from, LibraryFileState to, bool isAllowed) =>
        Assert.Equal(isAllowed, LibraryFile.CanMove(from, to));

    [Fact]
    public void Every_state_can_be_left_out_and_every_state_can_go_missing()
    {
        Assert.All(
            Enum.GetValues<LibraryFileState>(),
            state =>
            {
                Assert.True(LibraryFile.CanMove(state, state));
                Assert.True(LibraryFile.CanMove(state, LibraryFileState.Ignored));
                Assert.True(LibraryFile.CanMove(state, LibraryFileState.Missing));
            });
    }

    [Fact]
    public void A_change_that_is_not_allowed_changes_nothing()
    {
        var file = LibraryFile.Create(Guid.NewGuid(), "film.mkv", LibraryFileState.Ignored, Now);
        var version = file.Version;

        Assert.Throws<InvalidOperationException>(() => file.Accept(takesOver: false, Now));

        Assert.Equal((LibraryFileState.Ignored, version), (file.State, file.Version));
    }

    [Fact]
    public void What_a_person_chose_is_not_changed_by_what_a_scan_finds()
    {
        var file = LibraryFile.Create(Guid.NewGuid(), "film.mkv", LibraryFileState.NeedsReview, Now);
        file.Assign(new LibraryTarget(LibraryFileKind.Series, "Dockside", 1990, "tvmaze", "1"), season: 2, episodes: [5]);

        file.RecordName(new LibraryNameReading(LibraryFileKind.Movie, "Film", "film", 2001, null, [], [], null, null, null, []));
        file.Propose(new LibraryMatch(
            LibraryMatchSource.Provider, LibraryMatchConfidence.High, new LibraryTarget(LibraryFileKind.Movie, "Film", 2001, "tmdb", "9"), []));

        Assert.True(file.MatchLocked);
        Assert.Equal((LibraryFileKind.Series, "Dockside", "1", 2), (file.Kind, file.MatchTitle, file.MatchExternalId, file.SeasonNumber));
        Assert.Equal([5], file.EpisodeNumbers);
    }

    [Fact]
    public void An_imported_file_is_the_titles_that_has_it_and_nobodys_once_it_is_left_out()
    {
        var (title, other) = (Guid.NewGuid(), Guid.NewGuid());
        var file = LibraryFile.Create(Guid.NewGuid(), "film.mkv", LibraryFileState.Matched, Now);
        file.Accept(takesOver: false, Now);
        file.Register(title, [Guid.NewGuid()]);
        Assert.False(file.IsImportOf(title));

        file.RecordOrigin(LibraryFileOrigin.Imported);
        Assert.Equal((true, false), (file.IsImportOf(title), file.IsImportOf(other)));

        file.MarkIgnored(LibraryReasons.LeftOut, null);
        Assert.Equal((title, false), (file.WorkId, file.IsImportOf(title)));
    }

    [Fact]
    public void An_imported_file_is_still_the_removed_titles_until_something_else_is_known_of_it()
    {
        var title = Guid.NewGuid();
        var file = LibraryFile.Create(Guid.NewGuid(), "film.mkv", LibraryFileState.NeedsReview, Now);
        file.RecordOrigin(LibraryFileOrigin.Imported);
        file.LinkWork(title);

        file.LoseWork("The title was removed.");
        Assert.Equal((null, title, true), (file.WorkId, file.LetGoByWorkId, file.IsImportOf(title)));

        file.MarkNeedsReview(LibraryReasons.NoCandidate, null);
        Assert.Equal((null, false), (file.LetGoByWorkId, file.IsImportOf(title)));
    }

    [Fact]
    public void A_file_that_comes_back_is_what_it_was()
    {
        var file = LibraryFile.Create(Guid.NewGuid(), "film.mkv", LibraryFileState.Matched, Now);
        file.Accept(takesOver: false, Now);
        file.Register(Guid.NewGuid(), [Guid.NewGuid()]);
        var asset = file.AssetId;

        file.MarkMissing(Now);
        Assert.Equal((LibraryFileState.Missing, Now), (file.State, file.MissingSince));

        // A second look at a file that is still gone does not forget what it was.
        file.MarkMissing(Now.AddDays(1));
        Assert.Equal(LibraryFileState.Registered, file.EndAbsence());
        Assert.Equal((null, asset), (file.MissingSince, file.AssetId));
    }
}
