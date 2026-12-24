using Cinomni.Host.Updates;

namespace Cinomni.E2E.Host;

/// <summary>
/// The published releases as far as a browser journey is concerned: one version newer than any build.
/// The check is off unless a journey turns it on, and even then nothing here reaches GitHub.
/// </summary>
internal sealed class FixtureReleaseFeed : IReleaseFeed
{
    private const string NewerThanAnyBuild = "999.0.0-alpha.1";

    public Task<FeedAnswer> ReadAsync(string? etag, CancellationToken cancellationToken = default)
    {
        if (!SemanticVersion.TryParse(NewerThanAnyBuild, out var version))
        {
            throw new InvalidOperationException($"'{NewerThanAnyBuild}' is not a version.");
        }

        var release = new PublishedRelease(version, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return Task.FromResult<FeedAnswer>(new FeedAnswer.Listed([release], ETag: null, NotBefore: null));
    }
}
