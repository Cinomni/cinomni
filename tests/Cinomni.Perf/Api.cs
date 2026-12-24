using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>What one request cost, as the client saw it: time to the first byte, time to the last, and how many bytes the body held.</summary>
internal sealed record Reply(int Status, double HeadersMs, double TotalMs, long Bytes, byte[] Body)
{
    public bool Ok => Status is >= 200 and < 300;

    public JsonNode? Json() => Body.Length == 0 ? null : JsonNode.Parse(Body);

    public string Text() => Encoding.UTF8.GetString(Body);
}

/// <summary>
/// A signed-in client of the Host under test. Connections are kept alive between requests, as a browser keeps them, and the
/// response body is read in full inside the measurement, because the payload is part of what a page waits for.
/// </summary>
internal sealed class Api : IDisposable
{
    private readonly HttpClient _http;

    private Api(HttpClient http, string username)
    {
        _http = http;
        Username = username;
    }

    public string Username { get; }

    public string Token { get; private set; } = string.Empty;

    /// <summary>What the client says it can unpack. Null asks for plain answers, so that a size is the size of the content.</summary>
    public string? AcceptEncoding { get; set; }

    public static async Task<Api> LoginAsync(Uri baseAddress, string username, string? password = null)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), MaxConnectionsPerServer = 32 };
        var http = new HttpClient(handler) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(120) };
        var api = new Api(http, username);
        using var login = await http.PostAsync(
            "/api/identity/login",
            new StringContent(
                new JsonObject { ["username"] = username, ["password"] = password ?? Defaults.ViewerPassword }.ToJsonString(),
                Encoding.UTF8, "application/json"));
        var body = await login.Content.ReadAsStringAsync();
        if (!login.IsSuccessStatusCode || JsonNode.Parse(body)?["token"]?.GetValue<string>() is not { } token)
        {
            throw new InvalidOperationException($"Login of {username} failed: {(int)login.StatusCode} {body}");
        }

        api.Token = token;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return api;
    }

    public Task<Reply> GetAsync(string path, string? range = null, string? acceptEncoding = null) =>
        SendAsync(HttpMethod.Get, path, null, range, acceptEncoding);

    public Task<Reply> PostAsync(string path, JsonNode? body = null) => SendAsync(HttpMethod.Post, path, body, null, null);

    public Task<Reply> PutAsync(string path, JsonNode? body = null) => SendAsync(HttpMethod.Put, path, body, null, null);

    public async Task<Reply> SendAsync(HttpMethod method, string path, JsonNode? body, string? range, string? acceptEncoding)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        if (range is not null)
        {
            request.Headers.Range = RangeHeaderValue.Parse(range);
        }

        if ((acceptEncoding ?? AcceptEncoding) is { } encodings)
        {
            request.Headers.AcceptEncoding.ParseAdd(encodings);
        }

        var start = Stopwatch.GetTimestamp();
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var headers = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            // Bytes on the wire are what the server sent; a client that decodes would hold more.
            var wire = response.Content.Headers.ContentLength ?? bytes.Length;
            return new Reply((int)response.StatusCode, headers, total, wire, Unpack(bytes, response.Content.Headers.ContentEncoding.FirstOrDefault()));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return new Reply(0, 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0, Encoding.UTF8.GetBytes(exception.Message));
        }
    }

    /// <summary>Unpacked after the clock has stopped: a browser does it while the bytes arrive, and this measures the server.</summary>
    private static byte[] Unpack(byte[] bytes, string? encoding)
    {
        using var packed = new MemoryStream(bytes);
        using Stream? plain = encoding switch
        {
            "br" => new BrotliStream(packed, CompressionMode.Decompress),
            "gzip" => new GZipStream(packed, CompressionMode.Decompress),
            _ => null,
        };
        if (plain is null)
        {
            return bytes;
        }

        using var content = new MemoryStream();
        plain.CopyTo(content);
        return content.ToArray();
    }

    public void Dispose() => _http.Dispose();

    public static JsonNode Body(params (string Key, JsonNode? Value)[] values)
    {
        var node = new JsonObject();
        foreach (var (key, value) in values)
        {
            node[key] = value;
        }

        return node;
    }

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
