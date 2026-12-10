namespace Cinomni.Downloads.Usenet;

/// <summary>
/// Where a Usenet download is between its first article and the file Import takes, kept on the task
/// so a restart at any point resumes the right step. The task's state stays
/// <see cref="Contracts.DownloadState.Downloading"/> throughout; this says which part of it is running.
/// </summary>
public enum UsenetPhase
{
    /// <summary>Articles are being fetched (the release, or the recovery volumes a verification asked for).</summary>
    Fetching = 0,

    /// <summary>The files are being assembled and checked against the release's par2 data.</summary>
    Verifying = 1,

    /// <summary>par2 is rebuilding the blocks the server did not have.</summary>
    Repairing = 2,

    /// <summary>The archives are being listed, checked and extracted, and the video kept.</summary>
    Unpacking = 3,
}
