using Cinomni.Playback.Contracts;

namespace Cinomni.Playback.Persistence;

/// <summary>
/// What one viewer wants by default when a title does not say otherwise: the audio language, how subtitles
/// are used, and whether the next episode follows by itself. One row per viewer; no row means the viewer
/// never saved anything and the file's own defaults apply.
/// </summary>
public sealed class ViewerPlaybackSettings
{
    public const int LanguageMaxLength = 16;

    public Guid UserId { get; init; }

    public string? AudioLanguage { get; private set; }

    public SubtitleMode SubtitleMode { get; private set; } = SubtitleMode.Forced;

    public string? SubtitleLanguage { get; private set; }

    public bool AutoplayNext { get; private set; } = true;

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ViewerPlaybackSettings Create(Guid userId, DateTimeOffset now) => new() { UserId = userId, UpdatedAt = now };

    public void Apply(string? audioLanguage, SubtitleMode mode, string? subtitleLanguage, bool autoplayNext, DateTimeOffset now)
    {
        AudioLanguage = audioLanguage;
        SubtitleMode = mode;
        SubtitleLanguage = subtitleLanguage;
        AutoplayNext = autoplayNext;
        UpdatedAt = now;
    }
}

/// <summary>
/// The last audio and subtitle choice a viewer made while watching one series, kept by language because a
/// stream number means nothing on the next episode's file.
/// </summary>
public sealed class WorkTrackChoice
{
    public Guid UserId { get; init; }

    public Guid WorkId { get; init; }

    public string? AudioLanguage { get; private set; }

    /// <summary>Null: the viewer never chose. Otherwise off, or on with <see cref="SubtitleLanguage"/>.</summary>
    public bool? SubtitlesOn { get; private set; }

    public string? SubtitleLanguage { get; private set; }

    public bool SubtitleForced { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static WorkTrackChoice Create(Guid userId, Guid workId, DateTimeOffset now) =>
        new() { UserId = userId, WorkId = workId, UpdatedAt = now };

    public void ChooseAudio(string language, DateTimeOffset now)
    {
        AudioLanguage = language;
        UpdatedAt = now;
    }

    public void ChooseSubtitlesOff(DateTimeOffset now)
    {
        SubtitlesOn = false;
        SubtitleLanguage = null;
        SubtitleForced = false;
        UpdatedAt = now;
    }

    public void ChooseSubtitles(string language, bool forced, DateTimeOffset now)
    {
        SubtitlesOn = true;
        SubtitleLanguage = language;
        SubtitleForced = forced;
        UpdatedAt = now;
    }
}
