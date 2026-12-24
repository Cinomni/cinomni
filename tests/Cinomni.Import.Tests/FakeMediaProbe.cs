using System.Collections.Concurrent;
using Cinomni.Import.Contracts;
using Cinomni.Import.Probe;

namespace Cinomni.Import.Tests;

/// <summary>
/// Scripted <see cref="IMediaProbe"/> so import tests assert on stream extraction without a real
/// ffprobe binary (absent in dev; provided at deploy). <see cref="Fail"/> models a file nothing can be
/// made of, and <see cref="Outcome"/> an analyser that did not run or did not finish.
/// <para>
/// Results are scriptable <b>per path</b>: a season pack probes N different files, and a fake that
/// answered identically for every one of them could not tell "each file was probed and registered
/// with its own streams" from "one file was probed ten times". The path is the downloaded file's: it is
/// analysed before it lands.
/// </para>
/// </summary>
internal sealed class FakeMediaProbe : IMediaProbe
{
    private readonly ConcurrentDictionary<string, MediaInfo> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _failingPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The result for any path with no per-path script.</summary>
    public MediaInfo Result { get; set; } = new(
        "matroska,webm",
        DurationSeconds: 6000,
        Bitrate: 8_000_000,
        Streams:
        [
            new MediaStreamInfo(0, MediaStreamKind.Video, "h264", null, 1920, 1080, null, IsDefault: true, IsForced: false),
            new MediaStreamInfo(1, MediaStreamKind.Audio, "aac", "eng", null, null, 6, IsDefault: true, IsForced: false),
        ]);

    /// <summary>When true, every probe fails regardless of path.</summary>
    public bool Fail { get; set; }

    /// <summary>What happened to the analyser itself, when it is not that it read the file.</summary>
    public MediaProbeOutcome? Outcome { get; set; }

    public List<string> Probed { get; } = [];

    /// <summary>Scripts the result for one downloaded file (matched on the file name, case-insensitively).</summary>
    public void ScriptForFile(string fileName, MediaInfo mediaInfo) => _byPath[fileName] = mediaInfo;

    /// <summary>Scripts a probe failure for one downloaded file.</summary>
    public void FailForFile(string fileName) => _failingPaths[fileName] = true;

    public async Task<MediaProbeResult> InspectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var info = await ProbeAsync(filePath, cancellationToken);
        return Outcome is { } outcome
            ? new MediaProbeResult(outcome, MediaInfo.Empty)
            : new MediaProbeResult(info == MediaInfo.Empty ? MediaProbeOutcome.Unreadable : MediaProbeOutcome.Read, info);
    }

    public Task<MediaInfo> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Probed.Add(filePath);
        var fileName = Path.GetFileName(filePath);
        if (Fail || _failingPaths.ContainsKey(fileName))
        {
            return Task.FromResult(MediaInfo.Empty);
        }

        return Task.FromResult(_byPath.TryGetValue(fileName, out var scripted) ? scripted : Result);
    }
}
