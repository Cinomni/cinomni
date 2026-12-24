using Cinomni.Import.Contracts;

namespace Cinomni.Import.Probe;

/// <summary>
/// Port to the media analyser (ffprobe). The production adapter
/// (<see cref="FfprobeMediaProbe"/>) runs ffprobe as an isolated child process with an argv list and
/// a timeout, so a file crafted to exploit the decoder cannot compromise the backend.
/// Tests substitute a scripted fake. A probe that fails returns
/// <see cref="MediaInfo.Empty"/> rather than throwing: the asset still registers and can be
/// re-probed later (the FSM's probe-failure rule).
/// </summary>
public interface IMediaProbe
{
    Task<MediaInfo> ProbeAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same analysis for a caller that has to tell "this is not a video" from "it could not be
    /// analysed just now": a library file is judged by the answer, where an import only describes itself
    /// with it. By default a probe that came back with nothing counts as a file that could not be read.
    /// </summary>
    async Task<MediaProbeResult> InspectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var info = await ProbeAsync(filePath, cancellationToken);
        return new MediaProbeResult(info.Streams.Count > 0 ? MediaProbeOutcome.Read : MediaProbeOutcome.Unreadable, info);
    }
}

public enum MediaProbeOutcome
{
    Read = 1,

    /// <summary>The analyser ran and could make nothing of the file.</summary>
    Unreadable = 2,

    TimedOut = 3,

    /// <summary>The analyser itself could not be run, which says nothing about the file.</summary>
    Unavailable = 4,
}

public sealed record MediaProbeResult(MediaProbeOutcome Outcome, MediaInfo Info);
