namespace Cinomni.Import.Files;

/// <summary>
/// The library disk has no room for a file: the guard said so before a copy started, or the disk did
/// while it was being written. The file is not damaged and neither is the library; what is missing is
/// space, so the import waits for it.
/// </summary>
public sealed class LibraryFullException : IOException
{
    public LibraryFullException()
        : base("The library disk has no room for a copy of this file.")
    {
    }

    public LibraryFullException(string message)
        : base(message)
    {
    }

    public LibraryFullException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    // The system's own numbers for a full disk and for a spent quota: errno on Linux, and the Windows
    // equivalents, which arrive as an HRESULT.
    private const int NoSpaceLeft = 28;
    private const int QuotaExceeded = 122;
    private const int WindowsHandleDiskFull = unchecked((int)0x80070027);
    private const int WindowsDiskFull = unchecked((int)0x80070070);

    /// <summary>Whether <paramref name="exception"/> is how the system says that a disk is full.</summary>
    public static bool IsDiskFull(IOException exception) =>
        exception is LibraryFullException
        || (OperatingSystem.IsWindows()
            ? exception.HResult is WindowsHandleDiskFull or WindowsDiskFull
            : exception.HResult is NoSpaceLeft or QuotaExceeded);
}
