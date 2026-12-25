using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;

namespace Cinomni.Host;

/// <summary>
/// Compresses the text this server sends: the web client and the JSON it reads. A library of a thousand films
/// is over two megabytes of JSON each time Home opens, nothing on the home network and seconds on a phone away
/// from it. Video, artwork and archives are compressed already and are not listed, and neither is the live
/// update stream, whose lines have to leave one by one.
/// </summary>
internal static class ResponseCompressionSetup
{
    private static readonly string[] Text =
    [
        "application/json", "application/problem+json", "text/html", "text/css", "text/javascript",
        "application/javascript", "image/svg+xml", "text/vtt",
    ];

    public static IServiceCollection AddCinomniResponseCompression(this IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            // Safe over HTTPS here: a compressed answer gives a secret away only to somebody who can make the
            // victim's browser ask for it with text of theirs, and no browser sends this API's credentials by
            // itself. They travel in a header the page has to add.
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = Text;
        });

        // The fastest level: it takes a real library's JSON, which is full of ids, to a third or less in the same
        // time, and the server may be converting a film.
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        return services;
    }
}
