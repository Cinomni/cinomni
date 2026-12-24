using Cinomni.Playback.Application;

namespace Cinomni.Playback.Tests;

/// <summary>Every file is on disk unless a test says it went away: the paths the tests register are not real.</summary>
internal sealed class FakeMediaFiles : IMediaFiles
{
    private readonly HashSet<string> _gone = [];

    public void Remove(string path) => _gone.Add(path);

    public void Restore(string path) => _gone.Remove(path);

    public bool Exists(string path) => !_gone.Contains(path);
}
