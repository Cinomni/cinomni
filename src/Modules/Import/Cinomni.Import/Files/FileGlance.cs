namespace Cinomni.Import.Files;

/// <summary>What the disk says about a file without anybody reading it.</summary>
/// <param name="Size">How many bytes it has.</param>
/// <param name="WrittenAt">
/// When its content was last written. Linking it under another name, copying it the way an import does and
/// moving it all keep that time; writing into it, or putting another file in its place, as a rule does not.
/// </param>
/// <param name="Identity">Which file of the disk it is, or null where the platform numbers no files.</param>
public sealed record FileGlance(long Size, DateTimeOffset WrittenAt, string? Identity);

/// <summary>
/// What tells one file from another that has its name. The fingerprint alone does not: it covers the size and
/// the beginning, and a film can be written over behind that.
/// </summary>
/// <param name="Fingerprint">See <see cref="ContentFingerprint"/>.</param>
/// <param name="WrittenAt">When that content was written.</param>
public sealed record FileContent(string Fingerprint, DateTimeOffset WrittenAt);

/// <summary>Reads a <see cref="FileContent"/> in one go.</summary>
internal static class FileContents
{
    /// <summary>
    /// The content of the file at <paramref name="path"/>, or null when nothing is there. Whoever changes it
    /// while it is read is noticed: the glance before and the one after have to agree.
    /// </summary>
    public static async Task<FileContent?> ReadContentAsync(
        this IImportFileSystem fileSystem, string path, CancellationToken cancellationToken = default)
    {
        if (fileSystem.Glance(path) is not { } before)
        {
            return null;
        }

        var fingerprint = await fileSystem.ComputeFingerprintAsync(path, cancellationToken);
        return fileSystem.Glance(path) == before
            ? new FileContent(fingerprint, before.WrittenAt)
            : throw new IOException("The file changed while it was being read.");
    }
}
