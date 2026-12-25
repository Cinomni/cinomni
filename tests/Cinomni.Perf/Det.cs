namespace Cinomni.Perf;

/// <summary>
/// Deterministic randomness for the seed: the same inputs always give the same catalogue, ids included. The ids are
/// version-7 shaped (a millisecond timestamp first), because the web client orders "newest first" by id string.
/// </summary>
internal static class Det
{
    /// <summary>A fraction in [0, 1) that depends only on the two numbers (SplitMix64 over their combination).</summary>
    public static double Fraction(long a, long b = 0)
    {
        var bits = Mix(unchecked((ulong)a * 0x9E3779B97F4A7C15UL) ^ Mix(unchecked((ulong)b + 0xD1B54A32D192ED03UL)));
        return (bits >> 11) * (1.0 / (1UL << 53));
    }

    public static int Pick(long a, long b, int count) => (int)(Fraction(a, b) * count);

    /// <summary>FNV-1a, because string.GetHashCode is randomised per process and would break repeatability.</summary>
    private static ulong StableHash(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in text)
        {
            hash = unchecked((hash ^ c) * 1099511628211UL);
        }

        return hash;
    }

    public static ulong Mix(ulong value)
    {
        unchecked
        {
            value += 0x9E3779B97F4A7C15UL;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
            return value ^ (value >> 31);
        }
    }

    /// <summary>A UUIDv7-shaped id: the instant in the first 48 bits, then bits that depend on kind and number only.</summary>
    public static Guid Id(string kind, long number, DateTimeOffset instant)
    {
        var bytes = new byte[16];
        var millis = instant.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(millis >> (8 * (5 - i)));
        }

        var seed = (long)Mix(StableHash(kind)) ^ number;
        var random = new Random(unchecked((int)Mix((ulong)seed)));
        random.NextBytes(bytes.AsSpan(6));
        bytes[6] = (byte)(0x70 | (bytes[6] & 0x0F));
        bytes[8] = (byte)(0x80 | (bytes[8] & 0x3F));
        return new Guid(bytes, bigEndian: true);
    }
}
