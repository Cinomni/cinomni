namespace Cinomni.Import.Persistence;

/// <summary>
/// Column-width guard. Paths, container names and error messages originate from downloaded content
/// and the ffprobe output (arbitrary length); truncating before persist keeps one oversized value
/// from overflowing a column and rolling back the whole atomic write.
/// </summary>
internal static class Text
{
    public static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        // Never through the middle of a surrogate pair: half of one is not text PostgreSQL accepts.
        var cut = maxLength > 0 && char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
        return value[..cut];
    }
}
