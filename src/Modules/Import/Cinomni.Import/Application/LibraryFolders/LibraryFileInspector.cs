using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Cinomni.Import.Probe;

namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="IsSameContent">The content is the one already on record, so it was not analysed again.</param>
/// <param name="Problem">Why it is not a playable video, as one of <see cref="LibraryReasons"/>; null when it is.</param>
public sealed record LibraryFileInspection(
    string? Fingerprint,
    MediaInfo? Media,
    bool IsSameContent = false,
    string? Problem = null,
    string? Detail = null);

/// <summary>Reads one file: what its content is, and whether it is a video. Touches no database.</summary>
public sealed class LibraryFileInspector(ILibraryFileReader reader, IMediaProbe probe)
{
    /// <param name="knownFingerprint">The content on record. When it has not changed the file is not analysed.</param>
    public async Task<LibraryFileInspection> InspectAsync(
        string fullPath, string? knownFingerprint, CancellationToken cancellationToken = default)
    {
        var fingerprint = await reader.FingerprintAsync(fullPath, cancellationToken);
        if (fingerprint is null)
        {
            return new LibraryFileInspection(null, null, Problem: LibraryReasons.NotReadable, Detail: "The file could not be opened for reading.");
        }

        return fingerprint == knownFingerprint
            ? new LibraryFileInspection(fingerprint, null, IsSameContent: true)
            : await AnalyseAsync(fullPath, fingerprint, cancellationToken);
    }

    public async Task<LibraryFileInspection> AnalyseAsync(
        string fullPath, string? fingerprint, CancellationToken cancellationToken = default)
    {
        var result = await probe.InspectAsync(fullPath, cancellationToken);
        return result.Outcome switch
        {
            MediaProbeOutcome.Unavailable => new LibraryFileInspection(
                fingerprint, null, Problem: LibraryReasons.ProbeUnavailable, Detail: "The analyser (ffprobe) could not be started."),
            MediaProbeOutcome.TimedOut => new LibraryFileInspection(
                fingerprint, null, Problem: LibraryReasons.ProbeTimedOut, Detail: "Analysing the file took too long."),
            MediaProbeOutcome.Unreadable => new LibraryFileInspection(
                fingerprint, null, Problem: LibraryReasons.ProbeFailed, Detail: "The file could not be read as a video. It may be damaged or incomplete."),
            _ when !result.Info.Streams.Any(stream => stream.Kind == MediaStreamKind.Video) => new LibraryFileInspection(
                fingerprint, null, Problem: LibraryReasons.NotVideo, Detail: "The file holds no video."),
            _ => new LibraryFileInspection(fingerprint, result.Info),
        };
    }
}
