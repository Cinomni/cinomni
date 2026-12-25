namespace Cinomni.Playback.Application;

/// <summary>Whether a library file is on disk right now — a seam so a session is never opened over a file that is gone.</summary>
public interface IMediaFiles
{
    bool Exists(string path);
}

internal sealed class DiskMediaFiles : IMediaFiles
{
    public bool Exists(string path) => File.Exists(path);
}
