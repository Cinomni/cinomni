using Cinomni.Subtitles.Contracts;

namespace Cinomni.Subtitles.Files;

/// <summary>
/// Port for writing a downloaded subtitle to disk next to its video (a sidecar file). The production
/// adapter validates the content (untrusted provider data) and confines the write to the video's own
/// directory; tests substitute an in-memory fake.
/// </summary>
public interface ISubtitleFileStore
{
    /// <summary>
    /// Writes a download beside its video and returns where it landed, or null when something else has its
    /// name: that is the household's, and it stays exactly as it was. The one file accepted as already
    /// written is one that holds these very bytes, which is what a run that stopped before it recorded its
    /// download leaves behind. The file appears whole or not at all.
    /// </summary>
    Task<string?> WriteAsync(
        string videoPath,
        string language,
        bool forced,
        bool hearingImpaired,
        SubtitleFormat format,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The bytes of a subtitle this module wrote, or null when it is gone, oversized or not a plain
    /// file. Synchronization reads the original download through this and nothing else.
    /// </summary>
    Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Whether a plain file exists at <paramref name="path"/> (not a link, not a directory).</summary>
    bool Exists(string path);

    /// <summary>
    /// Whether the video is on the disk where the library has it. Where it is not, the disk may be away and
    /// the folder only what is left of its name, so nothing belongs beside it.
    /// </summary>
    bool HasVideo(string videoPath);

    /// <summary>
    /// The full paths of the plain files in the video's directory whose names start with the video's own,
    /// or none when the directory cannot be read.
    /// </summary>
    IReadOnlyList<string> ListBeside(string videoPath);

    /// <summary>
    /// Writes a synchronized copy of <paramref name="originalPath"/> beside it, under a name no other file
    /// has (<c>&lt;stem&gt;.&lt;lang&gt;[.forced][.hi].synced-&lt;token&gt;.&lt;ext&gt;</c>, see
    /// <see cref="SyncedSidecar"/>), and returns where it landed. It never replaces an existing file — not
    /// the copy being played, not anything the household keeps — and never writes to the original. The
    /// copy appears whole or not at all.
    /// </summary>
    Task<string> WriteSyncedAsync(string originalPath, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a synchronized copy nothing plays any more. Refuses anything not named as one of this
    /// module's copies or not sitting beside <paramref name="originalPath"/>, so it can never take a
    /// download, a household's own file, or anything elsewhere with it. A name does not say who wrote what the
    /// file holds now: <see cref="Sync.SyncedCopies"/> asks that before it calls this.
    /// </summary>
    Task DeleteSyncedAsync(string syncedPath, string originalPath, CancellationToken cancellationToken = default);
}
