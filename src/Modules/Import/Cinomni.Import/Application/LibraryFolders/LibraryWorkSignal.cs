namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// Wakes the scan and adoption workers as soon as somebody asks for something, instead of at their next
/// look at the database. Only a hint: the rows are what is owed, and a signal lost to a restart costs one
/// idle wait.
/// </summary>
public sealed class LibraryWorkSignal
{
    private readonly SemaphoreSlim scans = new(0, 1);
    private readonly SemaphoreSlim adoptions = new(0, 1);

    public void ScanRequested() => Release(scans);

    public void AdoptionRequested() => Release(adoptions);

    internal Task WaitForScanAsync(TimeSpan atMost, CancellationToken cancellationToken) => scans.WaitAsync(atMost, cancellationToken);

    internal Task WaitForAdoptionAsync(TimeSpan atMost, CancellationToken cancellationToken) => adoptions.WaitAsync(atMost, cancellationToken);

    private static void Release(SemaphoreSlim semaphore)
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already awake or about to be.
        }
    }
}
