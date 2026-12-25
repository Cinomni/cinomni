using Cinomni.Playback.Application;

namespace Cinomni.Host.Tests;

/// <summary>Library paths in HTTP tests are not real files; every one of them is "on disk".</summary>
internal sealed class PresentMediaFiles : IMediaFiles
{
    public bool Exists(string path) => true;
}
