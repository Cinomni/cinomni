using Cinomni.Import.Persistence;

namespace Cinomni.Host.Tests;

/// <summary>Imports on record, for the files a test says that Cinomni put in the library.</summary>
internal static class LandedImports
{
    public static ImportJob Of(string path, long size, string fingerprint, DateTimeOffset writtenAt)
    {
        var now = DateTimeOffset.UtcNow;
        var job = ImportJob.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/data/staging/release", now);
        job.BeginMatching(now);
        var match = job.RecordMatches([new ImportFileCandidate("/data/staging/release/file.mkv", size, fingerprint)], now)[0];
        job.Approve(now);
        match.MarkOperated(path, writtenAt);
        job.MarkOperated(now);
        return job;
    }
}
