using Cinomni.Kernel.Storage;

namespace Cinomni.Import.Tests;

/// <summary>A storage guard a test switches by hand, for each of the two disks an import touches.</summary>
internal sealed class SwitchableStorageGuard : IStorageGuard
{
    private const long Floor = 1000;

    /// <summary>Free bytes on each disk; null is a disk that is not mounted.</summary>
    public Dictionary<StorageArea, long?> Free { get; } = new()
    {
        [StorageArea.Library] = long.MaxValue / 2,
        [StorageArea.Staging] = long.MaxValue / 2,
    };

    /// <summary>What was asked for, in order, so a test can tell a copy from a hard link.</summary>
    public List<(StorageArea Area, long Bytes)> Asked { get; } = [];

    public StorageVerdict Check(StorageArea area, long neededBytes = 0)
    {
        Asked.Add((area, neededBytes));
        return Free[area] switch
        {
            null => new StorageVerdict(false, StorageReasons.Missing, null, Floor),
            < Floor => new StorageVerdict(false, StorageReasons.BelowFloor, Free[area], Floor),
            { } free when free - neededBytes < Floor => new StorageVerdict(false, StorageReasons.WouldNotFit, free, Floor),
            { } free => new StorageVerdict(true, StorageReasons.Ok, free, Floor),
        };
    }
}
