using System.Text.Json;
using System.Text.Json.Serialization;
using Cinomni.Import.Contracts;

namespace Cinomni.Import.Persistence;

/// <summary>A provider's id for something, as a name tag or an .nfo wrote it.</summary>
public sealed record LibraryExternalId(string Provider, string Value);

/// <summary>
/// What a file's name and folders say about it, before anybody is asked.
/// </summary>
/// <param name="TitleKey">The title with spelling, case and punctuation taken out of the comparison.</param>
/// <param name="NamesDisagree">The file and its folder name two different titles or years.</param>
/// <param name="IsPart">One piece of a film split over several files.</param>
public sealed record LibraryNameReading(
    LibraryFileKind Kind,
    string? Title,
    string? TitleKey,
    int? Year,
    int? Season,
    IReadOnlyList<int> Episodes,
    IReadOnlyList<int> Absolutes,
    DateOnly? AirDate,
    string? Edition,
    ReleaseQualityInfo? Quality,
    IReadOnlyList<LibraryExternalId> Ids,
    bool NamesDisagree = false,
    bool IsPart = false);

/// <summary>What a file is said to be: a work of the catalogue, a provider's record, or just a name.</summary>
public sealed record LibraryTarget(
    LibraryFileKind Kind,
    string Title,
    int? Year,
    string? Provider = null,
    string? ExternalId = null,
    Guid? WorkId = null);

/// <summary>One thing a file might be, kept so that a person can choose it.</summary>
public sealed record LibraryCandidate(
    LibraryFileKind Kind,
    string Title,
    int? Year,
    string? Provider = null,
    string? ExternalId = null,
    Guid? WorkId = null,
    string? Overview = null,
    string? PosterUrl = null);

/// <summary>The outcome of identifying a file. <see cref="Reason"/> says why it is not a confident one.</summary>
public sealed record LibraryMatch(
    LibraryMatchSource Source,
    LibraryMatchConfidence Confidence,
    LibraryTarget? Target,
    IReadOnlyList<LibraryCandidate> Candidates,
    string? Reason = null,
    string? Detail = null)
{
    public bool IsConfident => Confidence == LibraryMatchConfidence.High && Target is not null;
}

/// <summary>The jsonb documents a library file carries.</summary>
internal static class LibraryJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string? Write<T>(T? value) => value is null ? null : JsonSerializer.Serialize(value, Options);

    public static T? Read<T>(string? json) =>
        string.IsNullOrEmpty(json) ? default : JsonSerializer.Deserialize<T>(json, Options);
}
