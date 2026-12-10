using Cinomni.Library.Contracts;
using Cinomni.Playback.Encoding;
using Cinomni.Playback.Planning;

namespace Cinomni.Playback.Application;

/// <summary>
/// The planner's view of one library file, with the audio that will actually play. Shared by the session
/// a viewer opens and by the prepared copy made of the same file, so both are planned from the same facts.
/// </summary>
public sealed class PlaybackSourceReader(IVideoRangeProbe videoRange)
{
    /// <summary>
    /// Only the selected audio track's codec has to be one the client decodes — another track it cannot
    /// play is never sent to it.
    /// </summary>
    /// <param name="pictureArea">The picture inside bars the file carries, when known and usable; a conversion crops to it.</param>
    public async Task<PlaybackSource> ReadAsync(
        MediaVersionSummary version, int? audioIndex, int? imageSubtitle, PixelRect? pictureArea, CancellationToken cancellationToken)
    {
        var video = VideoOf(version);
        var selected = version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.StreamIndex == audioIndex);
        IReadOnlyList<string> audioCodecs = selected?.Codec is { } codec ? [codec] : [];

        // Library knows the range of anything Import read since it started reading it; for the rest the
        // file's own header is asked once, and the answer kept. A Dolby Vision file is asked for its
        // profile even when the range is already known: Library does not store the profile, and profile 5
        // must not be tone-mapped as if it had an HDR10 base layer.
        var range = video?.VideoRangeType;
        int? dolbyVisionProfile = null;
        if (video is not null && (range is null || range == VideoRangeType.DoVi))
        {
            if (range is null)
            {
                range = await videoRange.ProbeAsync(version.Id.Value, version.FullPath, cancellationToken);
            }

            if (range == VideoRangeType.DoVi)
            {
                dolbyVisionProfile = await videoRange.DolbyVisionProfileAsync(
                    version.Id.Value, version.FullPath, cancellationToken);
            }
        }

        return new PlaybackSource(
            ContainerOf(version.FullPath), video?.Codec, video?.Height, audioCodecs, video?.Width, version.Bitrate,
            SelectedAudioIsDefault: audioIndex == PlaybackTracks.DefaultAudio(version),
            VideoRange: range,
            AudioChannels: selected?.Channels,
            ImageSubtitleIndex: imageSubtitle,
            DolbyVisionProfile: dolbyVisionProfile,
            PictureArea: pictureArea);
    }

    public static MediaStreamSummary? VideoOf(MediaVersionSummary version) =>
        version.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);

    /// <summary>Maps a file extension to the ffprobe-style container name the client capabilities use.</summary>
    public static string ContainerOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mkv" => "matroska",
        ".mp4" or ".m4v" => "mp4",
        ".webm" => "webm",
        ".mov" => "mov",
        ".avi" => "avi",
        ".ts" => "mpegts",
        var other => other.TrimStart('.'),
    };
}
