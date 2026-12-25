namespace Cinomni.Host.Health;

/// <summary>What a volume answered when it was measured.</summary>
internal enum VolumeState
{
    /// <summary>Not measured yet.</summary>
    Unknown,

    /// <summary>The directory exists and its volume reported its size.</summary>
    Readable,

    /// <summary>The directory is not there: a mount is missing.</summary>
    Missing,

    /// <summary>The directory is there but its volume could not be interrogated.</summary>
    Unreadable,
}

/// <summary>The size of the volume a directory is on, as it was measured.</summary>
internal readonly record struct VolumeReading(VolumeState State, long FreeBytes, long TotalBytes)
{
    public static VolumeReading Unknown => new(VolumeState.Unknown, 0, 0);

    public static VolumeReading Failed => new(VolumeState.Unreadable, 0, 0);

    public static VolumeReading Absent => new(VolumeState.Missing, 0, 0);
}

/// <summary>Measures the volume a directory is on. Blocking, so only a sampler thread may call it.</summary>
internal delegate VolumeReading VolumeProbe(string path);

internal static class StorageVolumes
{
    /// <summary>
    /// Measures the volume <paramref name="path"/> is on. The path itself is handed to the volume query,
    /// not <c>Path.GetPathRoot</c> of it: on Linux the root of any absolute path is <c>/</c>, which is the
    /// container's root filesystem and not the mount a library or a backup directory actually lives on —
    /// so a full library volume read as ample, and an empty root volume made every mount look fine.
    /// </summary>
    public static VolumeReading Measure(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
        {
            return VolumeReading.Absent;
        }

        var drive = new DriveInfo(full);
        return new VolumeReading(VolumeState.Readable, drive.AvailableFreeSpace, drive.TotalSize);
    }
}
