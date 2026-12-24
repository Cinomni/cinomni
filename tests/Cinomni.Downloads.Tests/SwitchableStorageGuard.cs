using Cinomni.Kernel.Storage;

namespace Cinomni.Downloads.Tests;

/// <summary>A storage guard a test switches by hand: room, a full disk, or a mount that is gone.</summary>
internal sealed class SwitchableStorageGuard : IStorageGuard
{
    private StorageVerdict _verdict = new(true, StorageReasons.Ok, 100, 10);

    public void HasRoom() => _verdict = new(true, StorageReasons.Ok, 100, 10);

    public void IsFull() => _verdict = new(false, StorageReasons.BelowFloor, 5, 10);

    public void IsMissing() => _verdict = new(false, StorageReasons.Missing, null, 10);

    public void CannotTell() => _verdict = new(true, StorageReasons.Unreadable, null, 10);

    public StorageVerdict Check(StorageArea area, long neededBytes = 0) =>
        area == StorageArea.Staging ? _verdict : new(true, StorageReasons.Ok, null, 0);
}
