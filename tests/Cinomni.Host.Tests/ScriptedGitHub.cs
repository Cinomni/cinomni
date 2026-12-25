using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Cinomni.Host.Tests;

/// <summary>
/// Stands where the network would be for the check for new releases: it keeps every request that was made
/// and answers with what the test scripted. No test of the check ever reaches GitHub.
/// </summary>
internal sealed class ScriptedGitHub : HttpMessageHandler
{
    private readonly ConcurrentQueue<Recorded> _requests = new();

    internal sealed record Recorded(HttpMethod Method, Uri? Uri, IReadOnlyDictionary<string, string> Headers, bool HasBody);

    public IReadOnlyList<Recorded> Requests => [.. _requests];

    /// <summary>What the next request gets. A list with one alpha until a test says otherwise.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
        (_, _) => Task.FromResult(Releases(Release("0.1.0-alpha.5")));

    public void AnswerWith(Func<HttpResponseMessage> response) => Answer = (_, _) => Task.FromResult(response());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(new Recorded(
            request.Method,
            request.RequestUri,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase),
            request.Content is not null));
        return Answer(request, cancellationToken);
    }

    /// <summary>An entry shaped like GitHub's. Its own link points elsewhere, to prove that nobody follows it.</summary>
    public static Dictionary<string, object?> Release(string tag, bool? prerelease = null, bool draft = false) => new()
    {
        ["url"] = "https://api.example.test/releases/1",
        ["html_url"] = "https://elsewhere.example.test/not-the-notes",
        ["id"] = 1,
        ["tag_name"] = tag,
        ["name"] = $"Cinomni {tag}",
        ["draft"] = draft,
        ["prerelease"] = prerelease ?? tag.Contains('-'),
        ["published_at"] = draft ? null : "2026-12-01T10:00:00Z",
        ["assets"] = Array.Empty<object>(),
        ["body"] = "## Changed\n<script>alert(1)</script>",
    };

    public static HttpResponseMessage Releases(params object?[] entries) => Json(JsonSerializer.Serialize(entries));

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status(int status, params (string Name, string Value)[] headers)
    {
        var response = Json("{\"message\":\"sentinel-from-github\"}", (HttpStatusCode)status);
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }
}
