using Cinomni.Import.Contracts;
using Cinomni.Kernel.Identifiers;

namespace Cinomni.Import.Persistence;

/// <summary>Where fetching the artwork and structure of an adopted title has got to.</summary>
public enum LibraryEnrichment
{
    Pending = 1,
    Done = 2,

    /// <summary>The provider never answered, or there is none to ask. Refreshing the title by hand still works.</summary>
    GivenUp = 3,
}

/// <summary>
/// The catalogue work a title found on the disk became. It exists so that adopting is safe to interrupt:
/// a film with no provider id has nothing Catalog could recognise it by, and without this row a crash
/// between creating the work and saving the file would create it a second time. It also carries the one
/// refresh the title is owed, however many files it has.
/// </summary>
public sealed class LibraryWork
{
    public const int KeyMaxLength = 700;

    /// <summary>
    /// How often a title's structure is asked for before its files go back to review. With the delays of
    /// <see cref="DelayAfter"/> that is a little over an hour of a provider being down.
    /// </summary>
    public const int MaxAttempts = 8;

    public Guid Id { get; init; }

    /// <summary>What two files of one title agree on: the provider's id, or the title and year.</summary>
    public string Key { get; init; } = string.Empty;

    public LibraryFileKind Kind { get; init; }

    public string? Provider { get; private set; }

    public string? ExternalId { get; private set; }

    public string Title { get; init; } = string.Empty;

    public int? Year { get; init; }

    public Guid WorkId { get; private set; }

    public LibraryEnrichment Enrichment { get; private set; } = LibraryEnrichment.Pending;

    public int Attempts { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>When the record the catalogue has of the title was fetched from the provider.</summary>
    public DateTimeOffset? RefreshedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; init; }

    public static LibraryWork Create(string key, LibraryTarget target, Guid workId, DateTimeOffset now)
    {
        var work = new LibraryWork
        {
            Id = Uuid7.New(),
            Key = key,
            Kind = target.Kind,
            Title = Text.Truncate(target.Title, LibraryFile.TitleMaxLength)!,
            Year = target.Year,
            CreatedAt = now,
        };
        work.PointAt(workId, target.Provider, target.ExternalId, now);
        return work;
    }

    /// <summary>
    /// Follows the work the key stands for now: the first time, and after an administrator removed the
    /// earlier one and adopted the files again.
    /// </summary>
    public void PointAt(Guid workId, string? provider, string? externalId, DateTimeOffset now)
    {
        WorkId = workId;
        Provider = Text.Truncate(provider, LibraryFile.ProviderMaxLength);
        ExternalId = Text.Truncate(externalId, LibraryFile.ExternalIdMaxLength);
        Attempts = 0;
        RefreshedAt = null;
        if (provider is null || externalId is null)
        {
            Enrichment = LibraryEnrichment.GivenUp;
            NextAttemptAt = null;
            return;
        }

        Enrichment = LibraryEnrichment.Pending;
        NextAttemptAt = now;
    }

    /// <param name="fetchedAt">
    /// When the provider gave the record, which can be long ago for a title the catalogue already had.
    /// </param>
    public void MarkEnriched(DateTimeOffset fetchedAt)
    {
        Enrichment = LibraryEnrichment.Done;
        RefreshedAt = fetchedAt;
        NextAttemptAt = null;
    }

    public void MarkRefreshFailed(DateTimeOffset now)
    {
        Attempts++;
        if (Attempts >= MaxAttempts)
        {
            Enrichment = LibraryEnrichment.GivenUp;
            NextAttemptAt = null;
            return;
        }

        NextAttemptAt = now + DelayAfter(Attempts);
    }

    /// <summary>
    /// Asks once more, for a series whose stored structure does not have an episode found on the disk or
    /// whose provider was given up on. It never starts as the first attempt did: that one settles for a
    /// record that is already there and lets the provider's own pacing answer "not yet".
    /// </summary>
    public void AskAgain(DateTimeOffset now)
    {
        Enrichment = LibraryEnrichment.Pending;
        Attempts = 1;
        NextAttemptAt = now;
    }

    public static TimeSpan DelayAfter(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromSeconds(30),
        2 => TimeSpan.FromMinutes(1),
        3 => TimeSpan.FromMinutes(5),
        4 => TimeSpan.FromMinutes(10),
        _ => TimeSpan.FromMinutes(20),
    };
}
