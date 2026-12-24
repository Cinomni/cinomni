using System.IO.Compression;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Cinomni.Host.Tests;

/// <summary>
/// The JSON of a library is megabytes and reads itself well to compression; a film, and the lines of the live
/// update stream, must reach the browser as they are.
/// </summary>
public sealed class ResponseCompressionTests
{
    private static readonly string Library = string.Concat(Enumerable.Repeat("""{"title":"The Quiet Harbour","year":1998},""", 2_000));

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task Json_is_compressed_for_a_browser_that_asks_for_it(string encoding)
    {
        using var host = await StartAsync("application/json; charset=utf-8");

        var response = await AskAsync(host, encoding);

        Assert.Equal(encoding, Assert.Single(response.Content.Headers.ContentEncoding));
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
        var sent = await response.Content.ReadAsByteArrayAsync();
        Assert.True(sent.Length < Library.Length / 10, $"{sent.Length} of {Library.Length} bytes");
        await using Stream reader = encoding == "br"
            ? new BrotliStream(new MemoryStream(sent), CompressionMode.Decompress)
            : new GZipStream(new MemoryStream(sent), CompressionMode.Decompress);
        Assert.Equal(Library, await new StreamReader(reader).ReadToEndAsync());
    }

    [Theory]
    [InlineData("text/event-stream")]
    [InlineData("video/mp4")]
    [InlineData("video/mp2t")]
    [InlineData("application/vnd.apple.mpegurl")]
    [InlineData("image/jpeg")]
    public async Task What_streams_or_is_compressed_already_is_sent_as_it_is(string contentType)
    {
        using var host = await StartAsync(contentType);

        var response = await AskAsync(host, "br");

        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(Library, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_client_that_does_not_ask_gets_it_plain()
    {
        using var host = await StartAsync("application/json");

        Assert.Empty((await AskAsync(host, null)).Content.Headers.ContentEncoding);
    }

    private static async Task<HttpResponseMessage> AskAsync(IHost host, string? encoding)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://cinomni.test/");
        if (encoding is not null)
        {
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(encoding));
        }

        return await host.GetTestClient().SendAsync(request);
    }

    private static async Task<IHost> StartAsync(string contentType) =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services.AddCinomniResponseCompression())
                .Configure(app =>
                {
                    app.UseResponseCompression();
                    app.Run(context =>
                    {
                        context.Response.ContentType = contentType;
                        return context.Response.WriteAsync(Library);
                    });
                }))
            .StartAsync();
}
