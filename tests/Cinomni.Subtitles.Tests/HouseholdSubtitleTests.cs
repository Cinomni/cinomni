using System.Text;
using Cinomni.Catalog.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;
using Cinomni.Library.Contracts;
using Cinomni.Operations.Messaging;
using Cinomni.Operations.Settings;
using Cinomni.Subtitles.Application;
using Cinomni.Subtitles.Contracts;
using Cinomni.Subtitles.Files;
using Cinomni.Subtitles.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Subtitles.Tests;

/// <summary>
/// A film Cinomni imported, with a subtitle of the household's beside it. Driven through the module's own
/// events and commands against the production file store and a real folder: whatever happens, that file
/// keeps every byte, and it is what plays.
/// </summary>
public sealed class HouseholdSubtitleTests : IAsyncLifetime
{
    private const string Theirs = "1\n00:00:01,000 --> 00:00:02,000\nCorrected by hand\n";
    private const string Dropped = "Downloaded, and not kept because";

    private readonly string _library = Path.Combine(Path.GetTempPath(), "cinomni-household-subtitles", Guid.NewGuid().ToString("N"));
    private readonly FakeSubtitleProvider _provider = new();
    private readonly AdoptedFolders _adopted = new();
    private readonly Preferred _preferred = new();
    private ServiceProvider _host = null!;

    private string FilmFolder => Path.Combine(_library, "Metropolis (1927)");

    private string FilmPath => Beside("Metropolis (1927).mkv");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(FilmFolder);
        await File.WriteAllTextAsync(FilmPath, "a film");
        _host = await SubtitlesTestHost.CreateAsync(
            "cinomni_test_subtitles_household",
            _provider,
            new FakeSubtitleFileStore(),
            configure: services =>
            {
                services.AddSingleton<ISubtitleFileStore, LocalSubtitleFileStore>();
                services.AddSingleton<IAdoptedFiles>(_adopted);
                services.AddSingleton<ILiveOptions<SubtitlePreference>>(_preferred);
            });
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        if (Directory.Exists(_library))
        {
            Directory.Delete(_library, recursive: true);
        }
    }

    [Theory]
    [InlineData("Metropolis (1927).en.srt")]
    [InlineData("Metropolis (1927).eng.srt")]
    [InlineData("Metropolis (1927).EN.ass")]
    public async Task A_subtitle_already_there_counts_and_plays_and_nothing_is_searched_for(string name)
    {
        // Arrange
        var theirs = Place(name);

        // Act — the import itself, and somebody asking again.
        var assetId = await ImportAsync();
        await DrainAsync();
        await SearchAsync(assetId);
        await DrainAsync();

        // Assert
        await AssertTheirsPlaysAsync(assetId, theirs);
        Assert.Empty(_provider.Searches);
        Assert.Empty(_provider.Downloads);
        Assert.Equal(0, (await OnlySearchAsync(assetId)).Attempts);
    }

    [Fact]
    public async Task A_subtitle_added_while_there_was_no_provider_survives_the_first_pass_with_one()
    {
        // Arrange — imported with nothing to ask, so the search found nothing; then the household helped itself.
        _provider.IsConfigured = false;
        var assetId = await ImportAsync();
        await DrainAsync();
        Assert.Equal(SubtitleSearchState.NotFound, (await OnlySearchAsync(assetId)).State);
        var theirs = Place("Metropolis (1927).en.srt");
        _provider.IsConfigured = true;
        await LetTheRetryComeDueAsync();

        // Act
        await InScopeAsync<SubtitleCatchUp>(catchUp => catchUp.EnqueueAsync());
        await DrainAsync();

        // Assert
        await AssertTheirsPlaysAsync(assetId, theirs);
        Assert.Empty(_provider.Searches);
        Assert.Empty(_provider.Downloads);
    }

    [Fact]
    public async Task A_language_with_no_three_letter_code_on_the_list_counts_by_the_usual_name()
    {
        // Arrange
        _preferred.Current = new SubtitlePreference { WantedLanguages = ["tl"] };
        var theirs = Place("Metropolis (1927).tl.srt");

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        await AssertTheirsPlaysAsync(assetId, theirs, "tl");
        Assert.Empty(_provider.Searches);
    }

    [Theory]
    [InlineData("Metropolis (1927).srt")]
    [InlineData("Metropolis (1927).es.srt")]
    [InlineData("Metropolis (1927).en.forced.srt")]
    public async Task A_subtitle_that_is_not_the_one_wanted_stays_and_the_download_lands_beside_it(string name)
    {
        // Arrange
        var theirs = Place(name);

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        Assert.Equal(Theirs, await File.ReadAllTextAsync(theirs));
        var subtitle = Assert.Single(await ObtainedAsync(assetId));
        Assert.Equal(("fake", Beside("Metropolis (1927).en.srt")), (subtitle.Provider, subtitle.Path));
        Assert.Equal(_provider.Content, await File.ReadAllBytesAsync(subtitle.Path));
    }

    [Fact]
    public async Task A_subtitle_that_appears_while_one_is_fetched_stays_and_the_download_is_dropped_with_the_reason()
    {
        // Arrange
        _provider.WhileDownloading = () => Place("Metropolis (1927).en.srt");

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        await AssertTheirsPlaysAsync(assetId, Beside("Metropolis (1927).en.srt"));
        Assert.Contains($"{Dropped} a file Cinomni did not write has its name.", await ReasonAsync(assetId), StringComparison.Ordinal);
        Assert.Empty(LeftoverFiles());
    }

    [Fact]
    public async Task A_link_that_has_the_name_is_left_and_no_second_download_is_spent_on_it()
    {
        // Arrange
        Offer("file-1", "file-2", "file-3");
        var elsewhere = Path.Combine(_library, "elsewhere.srt");
        await File.WriteAllTextAsync(elsewhere, Theirs);
        File.CreateSymbolicLink(Beside("Metropolis (1927).en.srt"), elsewhere);

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        Assert.Equal(Theirs, await File.ReadAllTextAsync(elsewhere));
        Assert.Equal(SubtitleSearchState.NotFound, (await OnlySearchAsync(assetId)).State);
        Assert.Empty(await ObtainedAsync(assetId));
        Assert.Contains($"{Dropped} a file Cinomni did not write has its name.", await ReasonAsync(assetId), StringComparison.Ordinal);
        Assert.Single(_provider.Downloads);
    }

    [Fact]
    public async Task A_file_that_holds_exactly_what_was_downloaded_is_the_download()
    {
        // Arrange — a write that nobody recorded, met again by the search that repeats it.
        _provider.WhileDownloading = () => File.WriteAllBytes(Beside("Metropolis (1927).en.srt"), _provider.Content);

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        var subtitle = Assert.Single(await ObtainedAsync(assetId));
        Assert.Equal(("fake", Beside("Metropolis (1927).en.srt")), (subtitle.Provider, subtitle.Path));
        Assert.Equal(SubtitleSearchState.Available, (await OnlySearchAsync(assetId)).State);
    }

    [Fact]
    public async Task A_download_a_crash_left_unrecorded_plays_after_the_restart()
    {
        // Arrange — the file landed and the process stopped before the row was saved.
        await File.WriteAllBytesAsync(Beside("Metropolis (1927).en.srt"), _provider.Content);

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        var subtitle = Assert.Single(await ObtainedAsync(assetId));
        Assert.Equal(Beside("Metropolis (1927).en.srt"), subtitle.Path);
        Assert.Equal(SubtitleSearchState.Available, (await OnlySearchAsync(assetId)).State);
        Assert.Equal(["en"], await PlayableLanguagesAsync(assetId));
    }

    [Fact]
    public async Task Nothing_is_written_once_the_folder_is_adopted_while_the_search_runs()
    {
        // Arrange
        Offer("file-1", "file-2", "file-3");
        _provider.WhileDownloading = () => _adopted.Folder = FilmFolder;

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        Assert.Equal([FilmPath], Directory.EnumerateFiles(FilmFolder));
        Assert.Equal(SubtitleSearchState.NotFound, (await OnlySearchAsync(assetId)).State);
        Assert.Contains($"{Dropped} Cinomni only reads the folder of this video.", await ReasonAsync(assetId), StringComparison.Ordinal);
        Assert.Single(_provider.Downloads);
    }

    [Fact]
    public async Task Nothing_is_written_into_another_disk_at_the_path_of_the_library()
    {
        // Arrange — with a file of the same name on it, so that the video seems to be there.
        Offer("file-1", "file-2", "file-3");
        _provider.WhileDownloading = () => _adopted.IsLibraryAway = true;

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        Assert.Equal([FilmPath], Directory.EnumerateFiles(FilmFolder));
        Assert.Contains($"{Dropped} the library folder is not the one on record.", await ReasonAsync(assetId), StringComparison.Ordinal);
        Assert.Single(_provider.Downloads);
    }

    [Fact]
    public async Task Nothing_is_written_into_a_folder_the_video_is_not_in_any_more()
    {
        // Arrange — the disk went away and left an empty folder of the same name.
        Offer("file-1", "file-2", "file-3");
        _provider.WhileDownloading = () => File.Delete(FilmPath);

        // Act
        var assetId = await ImportAsync();
        await DrainAsync();

        // Assert
        Assert.Empty(Directory.EnumerateFileSystemEntries(FilmFolder));
        Assert.Equal(SubtitleSearchState.NotFound, (await OnlySearchAsync(assetId)).State);
        Assert.Contains($"{Dropped} the video is not where the library has it.", await ReasonAsync(assetId), StringComparison.Ordinal);
        Assert.Single(_provider.Downloads);
    }

    // -- helpers ---------------------------------------------------------------------------------

    private string Beside(string name) => Path.Combine(FilmFolder, name);

    private string Place(string name)
    {
        File.WriteAllText(Beside(name), Theirs);
        return Beside(name);
    }

    private void Offer(params string[] references) =>
        _provider.Candidates = [.. references.Select((reference, at) =>
            new Providers.ProviderCandidate($"Metropolis.1927.{at}", 90 - at, HearingImpaired: false, SubtitleFormat.Srt, reference))];

    private IEnumerable<string> LeftoverFiles() =>
        Directory.EnumerateFiles(FilmFolder).Where(path => path.EndsWith(".tmp", StringComparison.Ordinal));

    private async Task AssertTheirsPlaysAsync(Guid assetId, string theirs, string language = "en")
    {
        Assert.Equal(Theirs, await File.ReadAllTextAsync(theirs));
        Assert.Equal(new[] { FilmPath, theirs }.Order(), Directory.EnumerateFiles(FilmFolder).Order());
        var search = await OnlySearchAsync(assetId);
        Assert.Equal(SubtitleSearchState.Available, search.State);
        var subtitle = Assert.Single(await ObtainedAsync(assetId));
        Assert.Equal((StoredSubtitles.Provider, theirs, language), (subtitle.Provider, subtitle.Path, subtitle.Language));
        Assert.Equal(subtitle.Id.Value, search.SubtitleId);
        Assert.Equal([language], await PlayableLanguagesAsync(assetId));
    }

    private async Task<Guid> ImportAsync()
    {
        var assetId = Uuid7.New();
        await using var scope = _host.CreateAsyncScope();
        var work = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Metropolis", 1927, []);
        await scope.ServiceProvider.GetRequiredService<ILibraryCommands>().RegisterMediaAssetAsync(new RegisterMediaAssetRequest(
            assetId,
            work.Value.Value,
            [work.Value.Value],
            FilmPath,
            2_000_000_000,
            "matroska",
            [
                new MediaStreamInput(0, MediaStreamType.Video, "h264", null, null, 1920, 1080, null, null, true, false),
                new MediaStreamInput(1, MediaStreamType.Audio, "aac", "eng", 6, null, null, null, null, true, false),
            ]));
        return assetId;
    }

    private Task SearchAsync(Guid assetId) => InScopeAsync<ISubtitleSearch>(search => search.SearchForAssetAsync(assetId));

    private Task LetTheRetryComeDueAsync() => InScopeAsync<SubtitlesDbContext>(db => db.Searches.ExecuteUpdateAsync(
        set => set.SetProperty(search => search.UpdatedAt, DateTimeOffset.UtcNow.AddDays(-60))));

    private async Task<SubtitleSearchSummary> OnlySearchAsync(Guid assetId)
    {
        await using var scope = _host.CreateAsyncScope();
        return Assert.Single(await scope.ServiceProvider.GetRequiredService<ISubtitleQuery>().ListForAssetAsync(assetId));
    }

    private async Task<string> ReasonAsync(Guid assetId)
    {
        var search = await OnlySearchAsync(assetId);
        await using var scope = _host.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<ISubtitleQuery>().GetAsync(search.Id);
        return detail!.Candidates[0].Reason;
    }

    private async Task<IReadOnlyList<SubtitleAssetSummary>> ObtainedAsync(Guid assetId)
    {
        await using var scope = _host.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISubtitleQuery>().ListObtainedAsync(assetId);
    }

    private async Task<IReadOnlyList<string?>> PlayableLanguagesAsync(Guid assetId)
    {
        await using var scope = _host.CreateAsyncScope();
        var detail = await scope.ServiceProvider.GetRequiredService<ILibraryQuery>().GetAsync(new MediaAssetId(assetId));
        return [.. Assert.Single(detail!.Versions).Streams.Where(stream => stream.IsExternal).Select(stream => stream.Language)];
    }

    private async Task InScopeAsync<TService>(Func<TService, Task> act)
        where TService : notnull
    {
        await using var scope = _host.CreateAsyncScope();
        await act(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private async Task DrainAsync()
    {
        int handled;
        do
        {
            await using var scope = _host.CreateAsyncScope();
            handled = await scope.ServiceProvider.GetRequiredService<CommandProcessor>().ProcessBatchAsync()
                + await scope.ServiceProvider.GetRequiredService<OutboxRelay>().ProcessBatchAsync();
        }
        while (handled > 0);
    }

    /// <summary>The subtitles the household wants, changed by a test when it wants others.</summary>
    private sealed class Preferred : ILiveOptions<SubtitlePreference>
    {
        public SubtitlePreference Current { get; set; } = new();
    }
}
