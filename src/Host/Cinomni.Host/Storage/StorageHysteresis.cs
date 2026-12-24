namespace Cinomni.Host.Storage;

/// <summary>
/// The rule that keeps a volume hovering around its floor from flapping between paused and resumed.
/// <para>
/// A volume pauses when its free space falls below the floor and resumes only once it is above the floor
/// plus a margin. Without the margin a download that frees a few megabytes by finishing would resume,
/// take them again, pause again, and do so every sample.
/// </para>
/// </summary>
internal static class StorageHysteresis
{
    private const long MinimumMargin = 1024 * 1024;
    private const long MaximumMargin = 1024L * 1024 * 1024;

    /// <summary>A tenth of the floor, between a megabyte and a gigabyte, so it scales with the volume's purpose.</summary>
    public static long Margin(long floorBytes) => Math.Clamp(floorBytes / 10, MinimumMargin, MaximumMargin);

    /// <summary>Whether writes stay paused after this reading, given whether they were paused before it.</summary>
    public static bool NextPaused(bool paused, long freeBytes, long floorBytes) => paused
        ? freeBytes < floorBytes + Margin(floorBytes)
        : freeBytes < floorBytes;
}
