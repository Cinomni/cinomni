namespace Cinomni.Kernel.Storage;

/// <summary>
/// The places this installation writes to, as the guard knows them. A closed list on purpose: a module
/// asks about the area it is about to write into, never about a path, so the answer cannot be steered
/// at an arbitrary directory and no path ever travels through a contract.
/// </summary>
public enum StorageArea
{
    /// <summary>Where finished works live and imports land.</summary>
    Library,

    /// <summary>Where the download engine writes and imports read from.</summary>
    Staging,

    /// <summary>Scratch output of live transcodes.</summary>
    Transcodes,

    /// <summary>Copies prepared ahead of time for files the CPU cannot convert as fast as they play.</summary>
    Prepared,

    /// <summary>Database backups.</summary>
    Backups,
}

/// <summary>The reason codes a <see cref="StorageVerdict"/> carries. They are part of the contract.</summary>
public static class StorageReasons
{
    /// <summary>There is room, or nothing is known to be wrong.</summary>
    public const string Ok = "storage.ok";

    /// <summary>The volume is below its free-space floor, and stays refused until it recovers past a margin.</summary>
    public const string BelowFloor = "storage.below_floor";

    /// <summary>The volume is above its floor, but the write asked about would take it below.</summary>
    public const string WouldNotFit = "storage.would_not_fit";

    /// <summary>The directory is not there: a mount is missing. That is not the same thing as full.</summary>
    public const string Missing = "storage.missing";

    /// <summary>The directory is, holds or lies inside a folder of the household that is only ever read.</summary>
    public const string InLibraryFolder = "storage.in_library_folder";

    /// <summary>The volume could not be interrogated, or its last reading is too old to trust. Nothing is known to be wrong.</summary>
    public const string Unreadable = "storage.unreadable";
}

/// <summary>What the guard says about a write that is about to happen.</summary>
/// <param name="Allowed">Whether the write may go ahead.</param>
/// <param name="Reason">One of <see cref="StorageReasons"/>.</param>
/// <param name="FreeBytes">Free bytes on the volume at the last reading, or <c>null</c> when it is not known.</param>
/// <param name="FloorBytes">The free-space floor in force.</param>
public readonly record struct StorageVerdict(bool Allowed, string Reason, long? FreeBytes, long FloorBytes);

/// <summary>
/// Answers whether it is safe to start writing into a storage area, so a download, an import, a transcode
/// or a backup pauses instead of failing half-written when a disk fills up.
/// <para>
/// The answer is synchronous and cheap: it comes from the last reading a background sampler took and never
/// from a syscall on the caller's thread, because a free-space call on a stale network mount blocks for
/// ever. A missing volume is refused with its own reason; one that cannot be read is allowed, because
/// "cannot tell" is not "full". A volume that fell below its floor is not resumed the moment it climbs back
/// over it, only once it has a margin, so a transfer does not flap at the threshold.
/// </para>
/// </summary>
public interface IStorageGuard
{
    /// <param name="area">The area about to be written to.</param>
    /// <param name="neededBytes">What the write is about to take; 0 asks only whether the area is writable at all.</param>
    StorageVerdict Check(StorageArea area, long neededBytes = 0);
}

/// <summary>
/// The guard of a composition that has no storage to watch: every write is allowed. Registered by default
/// so a module's tests need no setup, and replaced by the Host's sampler-backed guard in production.
/// </summary>
public sealed class AlwaysAllowedStorageGuard : IStorageGuard
{
    public StorageVerdict Check(StorageArea area, long neededBytes = 0) =>
        new(true, StorageReasons.Ok, null, 0);
}
