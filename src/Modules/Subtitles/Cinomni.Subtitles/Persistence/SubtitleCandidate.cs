namespace Cinomni.Subtitles.Persistence;

/// <summary>
/// One scored candidate a provider returned for a search (append-only, keyed by <c>(SearchId, Seq)</c>).
/// The <see cref="DownloadRef"/> is the provider's opaque handle used to fetch the file.
/// </summary>
public sealed class SubtitleCandidate
{
    private const int TextMaxLength = 200;
    private const int RefMaxLength = 500;
    public const int ReasonMaxLength = 300;

    public Guid SearchId { get; init; }

    public int Seq { get; init; }

    public required string Provider { get; init; }

    public required string Release { get; init; }

    public int Score { get; init; }

    public bool HearingImpaired { get; init; }

    public required string DownloadRef { get; init; }

    /// <summary>
    /// Why the candidate scored what it did, in a sentence (<c>SubtitleCandidateScorer</c>), after why its
    /// download was dropped when it was.
    /// </summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>
    /// Records that this one was downloaded and dropped, and why (<paramref name="because"/> ends the
    /// sentence). It goes before the score's own reason, which is what a long text loses the end of.
    /// </summary>
    public void MarkDropped(string because) =>
        Reason = Text.Truncate($"Downloaded, and not kept because {because}. {Reason}".TrimEnd(), ReasonMaxLength)!;

    public static SubtitleCandidate Create(
        Guid searchId, int seq, string provider, string release, int score, bool hearingImpaired, string downloadRef, string reason = "") => new()
    {
        SearchId = searchId,
        Seq = seq,
        Provider = Text.Truncate(provider, TextMaxLength)!,
        Release = Text.Truncate(release, TextMaxLength)!,
        Score = score,
        HearingImpaired = hearingImpaired,
        DownloadRef = Text.Truncate(downloadRef, RefMaxLength)!,
        Reason = Text.Truncate(reason, ReasonMaxLength) ?? string.Empty,
    };
}
