using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Cinomni.Metadata.Contracts;
using Cinomni.Metadata.Providers;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// A metadata provider with a catalogue written by the test. It searches the way the real ones do, which
/// is what makes a wrong match possible: it returns every title that contains the words that were asked,
/// and the year only orders them.
/// </summary>
internal sealed class LabTitles(string name, MetadataMediaKind kind) : IMetadataSource
{
    private static readonly DateOnly Aired = new(2010, 1, 1);

    private readonly List<Entry> _entries = [];
    private readonly ConcurrentQueue<string> _searches = new();
    private readonly ConcurrentQueue<string> _lookups = new();
    private readonly ConcurrentQueue<string> _fetches = new();

    public string Name => name;

    public IReadOnlySet<MetadataMediaKind> SupportedKinds { get; } = new HashSet<MetadataMediaKind> { kind };

    /// <summary>False when the installation has no key for the provider.</summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>The provider does not answer anything.</summary>
    public bool IsDown { get; set; }

    /// <summary>Records cannot be fetched, though searches work: the case of an adoption that has to wait.</summary>
    public bool RecordsAreDown { get; set; }

    public IReadOnlyList<string> Searches => [.. _searches];

    public IReadOnlyList<string> Lookups => [.. _lookups];

    public IReadOnlyList<string> Fetches => [.. _fetches];

    /// <summary>Every question of any kind.</summary>
    public int Questions => _searches.Count + _lookups.Count + _fetches.Count;

    public void Forget()
    {
        _searches.Clear();
        _lookups.Clear();
        _fetches.Clear();
    }

    public void Add(string id, string title, int year, string? originalTitle = null, string? imdb = null, params int[] seasons)
    {
        _entries.RemoveAll(entry => entry.Id == id);
        _entries.Add(new Entry(id, title, year, originalTitle, imdb, seasons));
    }

    public Task<IReadOnlyList<ProviderMetadataCandidate>> SearchAsync(
        MetadataProviderQuery query,
        CancellationToken cancellationToken = default)
    {
        _searches.Enqueue($"{query.Term} ({query.Year})");
        if (IsDown)
        {
            throw new HttpRequestException("The provider is down.");
        }

        var words = Words(query.Term);
        return Task.FromResult<IReadOnlyList<ProviderMetadataCandidate>>(
        [
            .. _entries
                .Where(entry => words.Length > 0
                    && (words.All(Words(entry.Title).Contains) || words.All(Words(entry.OriginalTitle ?? string.Empty).Contains)))
                .OrderByDescending(entry => entry.Year == query.Year)
                .Take(20)
                .Select(ToCandidate),
        ]);
    }

    public bool CanLookUp(string idProvider, MetadataMediaKind lookupKind) =>
        lookupKind == kind && (idProvider == name || idProvider == "imdb");

    public Task<IReadOnlyList<ProviderMetadataCandidate>?> LookupAsync(
        string idProvider,
        string value,
        MetadataMediaKind lookupKind,
        CancellationToken cancellationToken = default)
    {
        _lookups.Enqueue($"{idProvider}:{value}");
        return Task.FromResult<IReadOnlyList<ProviderMetadataCandidate>?>(IsDown
            ? null
            : [.. _entries.Where(entry => (idProvider == "imdb" ? entry.Imdb : entry.Id) == value).Take(1).Select(ToCandidate)]);
    }

    public Task<ProviderMetadataResult?> FetchAsync(
        string externalId,
        MetadataMediaKind fetchKind,
        CancellationToken cancellationToken = default)
    {
        _fetches.Enqueue(externalId);
        var entry = IsDown || RecordsAreDown ? null : _entries.Find(candidate => candidate.Id == externalId);
        return Task.FromResult(entry is null ? null : ToRecord(entry));
    }

    private ProviderMetadataCandidate ToCandidate(Entry entry) => new(
        entry.Id, entry.Title, entry.Year, $"About {entry.Title}.", ExternalIdsOf(entry), entry.OriginalTitle);

    private ProviderMetadataResult ToRecord(Entry entry) => new(
        entry.Id,
        entry.Title,
        entry.OriginalTitle ?? entry.Title,
        entry.Year,
        $"About {entry.Title}.",
        100,
        "en",
        PosterUrl: null,
        BackdropUrl: null,
        RawJson: "{}",
        Artwork: [],
        Series: kind == MetadataMediaKind.Movie
            ? null
            : new ProviderSeriesDetails(
                SeriesStatus.Ended,
                Aired,
                LastAired: null,
                SeasonOrders.Official,
                ExternalIdsOf(entry),
                [.. entry.Seasons.Select((count, index) => new ProviderSeason(
                    index + 1, $"Season {index + 1}", null, count, Aired, null, $"{entry.Id}-{index + 1}"))],
                [.. entry.Seasons.SelectMany((count, index) => EpisodesOf(entry, index + 1, count))]),
        ExternalIds: ExternalIdsOf(entry));

    private static IEnumerable<ProviderEpisode> EpisodesOf(Entry entry, int season, int count) =>
        Enumerable.Range(1, count).Select(number => new ProviderEpisode(
            season,
            number,
            $"Part {number}",
            Overview: null,
            AbsoluteNumber: entry.Seasons.Take(season - 1).Sum() + number,
            Aired.AddDays((season - 1) * 365 + (number * 7)),
            AirDateTime: null,
            RuntimeMinutes: 45,
            StillUrl: null,
            ExternalId: $"{entry.Id}-{season}-{number}",
            IsSpecial: false));

    private ProviderExternalIds ExternalIdsOf(Entry entry) => new(
        TvdbId: name == "tvdb" ? entry.Id : null,
        ImdbId: entry.Imdb,
        TmdbId: name == "tmdb" ? entry.Id : null);

    /// <summary>The words of a title without case, accents or punctuation, which is how providers compare them.</summary>
    private static string[] Words(string title)
    {
        var plain = new StringBuilder(title.Length);
        foreach (var character in title.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark || character == '\'')
            {
                continue;
            }

            plain.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
        }

        return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed record Entry(string Id, string Title, int Year, string? OriginalTitle, string? Imdb, int[] Seasons);
}
