using Cinomni.Library.Contracts;
using Cinomni.Playback.Contracts;

namespace Cinomni.Playback.Application;

/// <summary>
/// The tracks of a file as a player offers them, and which of them the session plays. Pure: the
/// streams come from Library, the choice from the viewer or from what they chose last time.
/// </summary>
public static class PlaybackTracks
{
    /// <summary>
    /// Whether a subtitle stream can be shown as text. A sidecar Subtitles fetched always is (SubRip, ASS
    /// or WebVTT); an embedded one is when its codec is text — PGS and VobSub are pictures.
    /// </summary>
    public static bool CanDisplay(MediaStreamSummary stream) => SubtitleStreams.IsText(stream);

    public static IReadOnlyList<AudioTrackView> Audio(MediaVersionSummary version) =>
        version.Streams
            .Where(s => s.Type == MediaStreamType.Audio)
            .Select(s => new AudioTrackView(s.StreamIndex, s.Language, s.Codec, s.Channels, s.IsDefault))
            .ToList();

    /// <param name="canBurnIn">Whether this installation burns a picture subtitle in when a viewer picks it.</param>
    public static IReadOnlyList<SubtitleTrackView> Subtitles(MediaVersionSummary version, bool canBurnIn = false) =>
        version.Streams
            .Where(s => s.Type == MediaStreamType.Subtitle)
            .Select(s =>
            {
                var text = CanDisplay(s);
                return new SubtitleTrackView(
                    s.StreamIndex, s.Language, s.Codec, s.IsForced, s.IsDefault, s.IsExternal, text,
                    CanBurnIn: !text && canBurnIn);
            })
            .ToList();

    /// <summary>The audio stream a player picks from the file by itself: the one flagged default, else the first.</summary>
    public static int? DefaultAudio(MediaVersionSummary version)
    {
        var audio = version.Streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        return (audio.FirstOrDefault(s => s.IsDefault) ?? audio.FirstOrDefault())?.StreamIndex;
    }

    /// <summary>
    /// The audio stream to play: the viewer's explicit choice, else their last choice for this file while it
    /// still has it, else the series' last language, else the viewer's default language, else the file's
    /// default. False when an explicit choice names no audio stream.
    /// </summary>
    public static bool TrySelectAudio(
        MediaVersionSummary version, int? requested, int? remembered, out int? selected, TrackDefaults? defaults = null)
    {
        var audio = version.Streams.Where(s => s.Type == MediaStreamType.Audio).ToList();
        if (requested is { } index)
        {
            selected = index;
            return audio.Any(s => s.StreamIndex == index);
        }

        if (remembered is { } last && audio.Any(s => s.StreamIndex == last))
        {
            selected = last;
            return true;
        }

        foreach (var language in new[] { defaults?.SeriesAudioLanguage, defaults?.ViewerAudioLanguage })
        {
            var match = audio.Where(s => LanguageCodes.Same(s.Language, language))
                .OrderByDescending(s => s.IsDefault).ThenByDescending(s => s.Channels ?? 0).FirstOrDefault();
            if (match is not null)
            {
                selected = match.StreamIndex;
                return true;
            }
        }

        selected = DefaultAudio(version);
        return true;
    }

    /// <summary>
    /// The subtitle stream shown: none when the viewer turned them off, the viewer's explicit choice, else
    /// their last choice for this file (an explicit "off" included), else what they chose last on this series,
    /// else their default, else a forced or default track of the file. False when an explicit choice names no
    /// subtitle stream. <paramref name="audioIndex"/> is the audio stream that will play: forced tracks follow
    /// its language.
    /// </summary>
    public static bool TrySelectSubtitle(
        MediaVersionSummary version,
        PlaybackPreferences? preferences,
        int? remembered,
        out int? selected,
        bool rememberedOff = false,
        TrackDefaults? defaults = null,
        int? audioIndex = null)
    {
        var subtitles = version.Streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        if (preferences?.SubtitlesOff == true)
        {
            selected = null;
            return true;
        }

        if (preferences?.SubtitleStreamIndex is { } index)
        {
            selected = index;
            return subtitles.Any(s => s.StreamIndex == index);
        }

        if (remembered is { } last && subtitles.Any(s => s.StreamIndex == last))
        {
            selected = last;
            return true;
        }

        if (remembered is null && rememberedOff)
        {
            selected = null;
            return true;
        }

        var audioLanguage = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.StreamIndex == audioIndex)?.Language;
        var text = subtitles.Where(CanDisplay).ToList();
        if (defaults?.SeriesSubtitles is { } series)
        {
            selected = series.Mode == SubtitleMode.Off ? null : PickByLanguage(text, series.Language, series.Forced);
            if (series.Mode == SubtitleMode.Off || selected is not null)
            {
                return true;
            }
        }

        if (defaults?.ViewerSubtitles is { } viewer)
        {
            selected = viewer.Mode switch
            {
                SubtitleMode.Off => null,
                SubtitleMode.Forced => (text.FirstOrDefault(s => s.IsForced && LanguageCodes.Same(s.Language, audioLanguage))
                    ?? text.FirstOrDefault(s => s.IsForced))?.StreamIndex,
                _ => PickByLanguage(text, viewer.Language, forced: false),
            };
            if (viewer.Mode != SubtitleMode.Always || selected is not null)
            {
                return true;
            }
        }

        selected = subtitles.FirstOrDefault(s => s.IsForced || s.IsDefault)?.StreamIndex;
        return true;
    }

    /// <summary>The text track in a language, the full one unless a forced one is wanted; null when the file has none in it.</summary>
    private static int? PickByLanguage(IReadOnlyList<MediaStreamSummary> text, string? language, bool forced)
    {
        if (language is null)
        {
            return null;
        }

        var inLanguage = text.Where(s => LanguageCodes.Same(s.Language, language)).ToList();
        return (inLanguage.FirstOrDefault(s => s.IsForced == forced) ?? inLanguage.FirstOrDefault(s => !s.IsForced)
            ?? inLanguage.FirstOrDefault())?.StreamIndex;
    }
}

/// <summary>What a viewer wants by language when the file or the session says nothing: the series' last choice, then their default.</summary>
public sealed record TrackDefaults(
    string? SeriesAudioLanguage,
    string? ViewerAudioLanguage,
    SubtitleWant? SeriesSubtitles,
    SubtitleWant? ViewerSubtitles);

/// <summary>A subtitle wish: off, forced only, or a language (a forced track of it when <paramref name="Forced"/>).</summary>
public sealed record SubtitleWant(SubtitleMode Mode, string? Language, bool Forced = false);

/// <summary>
/// Language codes as files and viewers write them: <c>en</c>, <c>eng</c>, <c>pt-BR</c> all name a language,
/// and two of them are the same language when they agree on the primary one.
/// </summary>
public static class LanguageCodes
{
    private static readonly Dictionary<string, string> TwoLetter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en", ["spa"] = "es", ["fre"] = "fr", ["fra"] = "fr", ["ger"] = "de", ["deu"] = "de",
        ["ita"] = "it", ["por"] = "pt", ["rus"] = "ru", ["jpn"] = "ja", ["kor"] = "ko", ["chi"] = "zh",
        ["zho"] = "zh", ["dut"] = "nl", ["nld"] = "nl", ["swe"] = "sv", ["nor"] = "no", ["dan"] = "da",
        ["fin"] = "fi", ["pol"] = "pl", ["tur"] = "tr", ["ara"] = "ar", ["heb"] = "he", ["hin"] = "hi",
        ["cze"] = "cs", ["ces"] = "cs", ["gre"] = "el", ["ell"] = "el", ["hun"] = "hu", ["cat"] = "ca",
        ["ukr"] = "uk", ["rum"] = "ro", ["ron"] = "ro", ["tha"] = "th", ["vie"] = "vi",
    };

    /// <summary>The primary language in lower case, as two letters where this knows the three-letter form.</summary>
    public static string? Primary(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var primary = code.Trim().Split('-', '_')[0].ToLowerInvariant();
        return TwoLetter.TryGetValue(primary, out var two) ? two : primary;
    }

    public static bool Same(string? a, string? b) => Primary(a) is { } left && left == Primary(b);

    /// <summary>Whether this is a language code worth keeping: letters and hyphens, a few characters.</summary>
    public static bool IsValid(string? code) =>
        code is { Length: >= 2 and <= 16 } && code.All(c => char.IsAsciiLetter(c) || c == '-');
}
