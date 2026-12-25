namespace Cinomni.Metadata.Contracts;

/// <summary>Whether the providers answered, which is a different question from what they found.</summary>
public enum MetadataAnswerStatus
{
    /// <summary>Everybody who could be asked answered. An empty answer means there is no such title.</summary>
    Answered = 1,

    /// <summary>
    /// Somebody did not answer. What the others found still counts; what nobody found may exist, so the
    /// caller asks again later instead of concluding anything.
    /// </summary>
    Unavailable = 2,

    /// <summary>No provider that covers the question is configured, so nobody was asked.</summary>
    NoProvider = 3,
}

/// <summary>What the providers said about one title or one id.</summary>
public sealed record MetadataAnswer(MetadataAnswerStatus Status, IReadOnlyList<MetadataCandidate> Candidates);

/// <summary>
/// Asks the providers what a file somebody already has is. It is <see cref="IMetadataSearch"/> for a caller
/// that acts on the answer without a person reading it first: a provider that failed is reported, where a
/// search on a screen just shows what the others found.
/// </summary>
public interface IMetadataIdentification
{
    /// <summary>The titles that match a term. Live, and nothing is persisted.</summary>
    Task<MetadataAnswer> SearchAsync(
        string term,
        int? year,
        MetadataMediaKind kind,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The title an external id belongs to: at most one candidate. <paramref name="idProvider"/> is the
    /// service that numbers it (<c>tmdb</c>, <c>tvdb</c>, <c>tvmaze</c> or <c>imdb</c>), which need not be
    /// the one that answers.
    /// </summary>
    Task<MetadataAnswer> FindByIdAsync(
        string idProvider,
        string value,
        MetadataMediaKind kind,
        CancellationToken cancellationToken = default);
}
