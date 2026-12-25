namespace Cinomni.Playback.Application;

/// <summary>The error codes a playback request can fail with — the <c>error</c> half of the envelope.</summary>
public static class PlaybackErrors
{
    /// <summary>No asset, no playable version, or one this account may not see — deliberately indistinguishable.</summary>
    public const string AssetNotFound = "playback.asset_not_found";

    /// <summary>FFmpeg could not produce a stream; the reason is on the transcode job.</summary>
    public const string TranscodeFailed = "playback.transcode_failed";

    /// <summary>The node or the account is already running as many transcodes as it is allowed.</summary>
    public const string TranscodeLimit = "playback.transcode_limit";

    /// <summary>
    /// A player tried by itself to carry on a stream its viewer had ended from another of their devices. Asked
    /// for by the viewer, the same request starts a new one.
    /// </summary>
    public const string StreamEnded = "playback.stream_ended";

    /// <summary>
    /// The file cannot be converted here as fast as it plays, and a copy that plays everywhere is being
    /// prepared for it; the message says when it should be ready.
    /// </summary>
    public const string Preparing = "playback.preparing";

    /// <summary>The request named a track or a quality the file does not offer.</summary>
    public const string InvalidPreference = "playback.invalid_preference";

    /// <summary>
    /// The library knows the file but it is not on disk: a scan found it gone, it was removed, or its storage
    /// is not mounted. Only ever answered to somebody who may see the title.
    /// </summary>
    public const string SourceMissing = "playback.source_missing";

    /// <summary>A playback setting was not valid (a language that is not a language code).</summary>
    public const string InvalidSetting = "playback.invalid_setting";

    /// <summary>
    /// The disk that conversions write to is below its free-space floor, so no new conversion is started.
    /// Direct play and streams already running are not affected.
    /// </summary>
    public const string StorageLow = "playback.storage_low";
}
