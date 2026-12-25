using System.Security.Cryptography;

namespace Cinomni.Import.Files;

/// <summary>
/// The content fingerprint of a media file: its length and a hash of its first part. Partial on purpose,
/// so that recognising a 40 GB file does not mean reading 40 GB; the length is part of it, and two
/// different videos of the same length with the same first megabyte are not something that happens.
/// </summary>
internal static class ContentFingerprint
{
    private const int PrefixBytes = 1 * 1024 * 1024;

    public static async Task<string> ComputeAsync(string path, FileShare share, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        var length = stream.Length;
        var buffer = new byte[(int)Math.Min(length, PrefixBytes)];
        var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return $"{length:x}-{Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read)))}";
    }
}
