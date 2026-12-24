using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Cinomni.Host.Updates;

/// <summary>One published release that passed every check: a version and when it was published.</summary>
internal sealed record PublishedRelease(SemanticVersion Version, DateTimeOffset PublishedAt)
{
    /// <summary>
    /// The page with its notes. Written from the validated version, never taken from the answer: the only
    /// address the console can be made to link to is a release of this repository.
    /// </summary>
    public string NotesUrl => $"https://github.com/{GitHubReleaseFeed.Repository}/releases/tag/{Version}";
}

/// <summary>
/// Reads the list of releases as the hostile input it is. An entry that is not what a release of this
/// project looks like is left out by itself; the rest of the answer still counts.
/// </summary>
internal static class ReleaseListParser
{
    /// <summary>The longest notes GitHub stores. A longer text is not something it published.</summary>
    public const int MaxNotesLength = 125_000;

    /// <summary>As many as one page holds; the newest are kept.</summary>
    public const int MaxReleases = 100;

    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 16 };

    /// <summary>
    /// The usable releases, newest first. False when the answer is not a list, or is one in which nothing
    /// at all could be read: either says the answer changed shape, not that there are no releases.
    /// </summary>
    public static bool TryParse(ReadOnlyMemory<byte> json, [NotNullWhen(true)] out IReadOnlyList<PublishedRelease>? releases)
    {
        releases = null;
        try
        {
            using var document = JsonDocument.Parse(json, Strict);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var entries = document.RootElement.EnumerateArray().Select(Read).ToList();
            if (entries.Count > 0 && entries.All(entry => entry.Kind == EntryKind.Malformed))
            {
                return false;
            }

            releases = entries
                .Select(entry => entry.Release)
                .OfType<PublishedRelease>()
                .OrderByDescending(release => release.Version)
                .Take(MaxReleases)
                .ToList();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private enum EntryKind
    {
        Malformed,
        Draft,
        Published,
    }

    private static (EntryKind Kind, PublishedRelease? Release) Read(JsonElement entry)
    {
        try
        {
            if (entry.ValueKind != JsonValueKind.Object || !TryReadFlag(entry, "draft", out var draft))
            {
                return (EntryKind.Malformed, null);
            }

            if (draft)
            {
                return (EntryKind.Draft, null);
            }

            return ReadPublished(entry) is { } release
                ? (EntryKind.Published, release)
                : (EntryKind.Malformed, null);
        }
        catch (InvalidOperationException)
        {
            // A string that is not valid text, such as half of a surrogate pair.
            return (EntryKind.Malformed, null);
        }
    }

    private static PublishedRelease? ReadPublished(JsonElement entry)
    {
        // The tag is the version and nothing else: no "v", no build metadata, no second spelling.
        if (!TryReadString(entry, "tag_name", out var tag)
            || !SemanticVersion.TryParse(tag, out var version)
            || version.ToString() != tag)
        {
            return null;
        }

        // The flag and the tag say the same thing twice. When they disagree, one of them is wrong, and
        // offering a prerelease as stable is the mistake that matters.
        if (!TryReadFlag(entry, "prerelease", out var prerelease) || prerelease != version.IsPrerelease)
        {
            return null;
        }

        return HasAcceptableNotes(entry)
            && entry.TryGetProperty("published_at", out var published)
            && published.ValueKind == JsonValueKind.String
            && published.TryGetDateTimeOffset(out var publishedAt)
                ? new PublishedRelease(version, publishedAt.ToUniversalTime())
                : null;
    }

    /// <summary>The notes are not kept or shown; this only refuses an entry whose notes cannot be genuine.</summary>
    private static bool HasAcceptableNotes(JsonElement entry) =>
        !entry.TryGetProperty("body", out var body)
        || body.ValueKind == JsonValueKind.Null
        || (body.ValueKind == JsonValueKind.String && body.GetString()!.Length <= MaxNotesLength);

    private static bool TryReadString(JsonElement entry, string name, [NotNullWhen(true)] out string? value)
    {
        value = entry.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return value is not null;
    }

    private static bool TryReadFlag(JsonElement entry, string name, out bool value)
    {
        value = false;
        if (!entry.TryGetProperty(name, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = property.GetBoolean();
        return true;
    }
}
