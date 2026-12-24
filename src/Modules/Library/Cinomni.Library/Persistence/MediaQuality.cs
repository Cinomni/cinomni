using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cinomni.Library.Persistence;

/// <summary>
/// The controlled quality value-object stored on a version as <c>jsonb</c> (the one legitimate JSON
/// column in the library schema; the queryable structural quality lives in the
/// relational <c>MediaStream</c>). For the movie slice only the resolution is derived (from the video
/// stream geometry); source/modifier come from the release parse and are filled in later.
/// </summary>
public sealed record MediaQuality(string? Source, string? Resolution, string? Modifier, int Revision)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static MediaQuality Unknown { get; } = new(Source: null, Resolution: null, Modifier: null, Revision: 1);

    /// <summary>
    /// Derives a resolution label from the size of the picture (e.g. 1920x1080 → "1080p"). Either side is
    /// enough, because a file is stored without its black bars: a wide 1080p film keeps its width and has
    /// 800 lines, and a 4:3 one keeps its lines and is 1440 across.
    /// </summary>
    public static MediaQuality FromPicture(int? width, int? height) => (width ?? 0, height ?? 0) switch
    {
        (<= 0, <= 0) => Unknown,
        (>= 3500, _) or (_, >= 2000) => Unknown with { Resolution = "2160p" },
        (>= 1800, _) or (_, >= 1000) => Unknown with { Resolution = "1080p" },
        (>= 1200, _) or (_, >= 700) => Unknown with { Resolution = "720p" },
        (>= 1000, _) or (_, >= 570) => Unknown with { Resolution = "576p" },
        (>= 840, _) or (_, >= 470) => Unknown with { Resolution = "480p" },
        _ => Unknown with { Resolution = "SD" },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static MediaQuality FromJson(string json) =>
        JsonSerializer.Deserialize<MediaQuality>(json, JsonOptions) ?? Unknown;
}
