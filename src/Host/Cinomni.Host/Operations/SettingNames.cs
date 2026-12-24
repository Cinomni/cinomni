using Cinomni.Operations.Settings;

namespace Cinomni.Host.Operations;

/// <summary>
/// What a person calls each setting: the label it has on the settings page, which a test holds to this list. A
/// message about a setting uses it, because a key names the setting to a program and to the operator's
/// documentation, and means nothing on the page where the message is read.
/// </summary>
internal static class SettingNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["backup.keepCount"] = "Backups to keep",
        ["catalog.trendingList.enabled"] = "Add trending titles",
        ["decision.evaluationRetention"] = "Evaluation retention",
        ["downloads.metadataTimeout"] = "Magnet metadata timeout",
        ["downloads.stallTimeout"] = "Stalled download timeout",
        ["import.movieNaming"] = "Movie file names",
        ["library.scanInterval"] = "Library folder scan",
        ["metadata.contentRatingRegion"] = "Classification region",
        ["metadata.snapshotRetention"] = "Snapshot retention",
        ["metadata.tmdb.apiKey"] = "TMDB API key",
        ["metadata.tvdb.apiKey"] = "TheTVDB API key",
        ["metadata.tvdb.pin"] = "TheTVDB subscriber PIN",
        ["monitoring.searchDelay"] = "Search delay after air",
        ["playback.audioBitrateKbps"] = "Audio bitrate (kbps)",
        ["playback.burnInImageSubtitles"] = "Burn in picture subtitles",
        ["playback.encoderPreset"] = "Encoder speed",
        ["playback.encoderThreads"] = "Software encoder threads",
        ["playback.hardwareBackend"] = "Preferred hardware",
        ["playback.hardwareDecoding"] = "Hardware decoding",
        ["playback.hardwareTranscodingEnabled"] = "Hardware transcoding",
        ["playback.maxAudioChannels"] = "Maximum audio channels",
        ["playback.maxBitrateKbps"] = "Maximum bitrate (kbps)",
        ["playback.maxResolution"] = "Maximum resolution",
        ["playback.outputCodec"] = "Output codec",
        ["playback.preparedCopies"] = "Prepared copies",
        ["playback.preparedCopySpaceGb"] = "Prepared copy space (GB)",
        ["playback.softwareMaxResolution"] = "Software encoder maximum resolution",
        ["playback.toneMapAlgorithm"] = "Tone mapping curve",
        ["playback.toneMapping"] = "HDR tone mapping",
        ["playback.videoQuality"] = "Video quality (15–40)",
        ["requests.defaultOpenRequestLimit"] = "Open requests per account",
        ["retention.backup.interval"] = "Backup interval",
        ["retention.decision.interval"] = "Evaluation purge interval",
        ["retention.metadata.interval"] = "Snapshot purge interval",
        ["retention.operations.auditRetention"] = "Activity log retention",
        ["retention.operations.batchSize"] = "Purge batch size",
        ["retention.operations.completedCommandRetention"] = "Completed command retention",
        ["retention.operations.failedCommandRetention"] = "Failed command retention",
        ["retention.operations.interval"] = "Purge interval",
        ["retention.operations.outboxRetention"] = "Outbox retention",
        ["security.anonymousRateLimitPermits"] = "Sign-in attempts per client",
        ["security.anonymousRateLimitWindow"] = "Sign-in attempt window",
        ["storage.minFreeBytes"] = "Free space floor (bytes)",
        ["storage.recycleRetentionDays"] = "Recycle folder retention (days)",
        ["subtitles.forced"] = "Forced only",
        ["subtitles.hearingImpaired"] = "Hearing-impaired only",
        ["subtitles.wantedLanguages"] = "Wanted languages",
        ["updates.channel"] = "Check for new releases",
    };

    /// <summary>The name of a setting; its key when it has none, which is still better than nothing.</summary>
    public static string Of(string key) => Names.GetValueOrDefault(key, key);

    /// <summary>
    /// The same message with every setting called by its name. The rules that refuse a value also stop a start with
    /// an unusable configuration, where the operator needs the key; that is why they are written with it.
    /// </summary>
    public static string InWords(string message, IEnumerable<SettingDefinition> definitions)
    {
        // The longest first: one path can begin with another.
        var identifiers = definitions
            .Where(definition => Names.ContainsKey(definition.Key))
            .SelectMany(definition => new[] { (Identifier: definition.ConfigurationPath, definition.Key), (Identifier: definition.Key, definition.Key) })
            .OrderByDescending(entry => entry.Identifier.Length);

        return identifiers.Aggregate(
            message, (text, entry) => text.Replace(entry.Identifier, Names[entry.Key], StringComparison.Ordinal));
    }
}
