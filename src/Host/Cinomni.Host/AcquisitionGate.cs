using Cinomni.Kernel.Acquisition;
using Microsoft.AspNetCore.Http;

namespace Cinomni.Host;

/// <summary>
/// Answers every request that would start or change an acquisition with <c>not_configured</c> when this
/// installation has no download engine, before any of it runs. What it covers is a short list by
/// design: asking for something to be found and downloaded, handing a release over, and acting on a
/// transfer. Reading, rejecting, and everything about the library is left alone.
/// </summary>
internal sealed class AcquisitionGate : IEndpointFilter
{
    private static readonly string[] ActionSuffixes = ["/search", "/grab", "/retry", "/approve"];

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var availability = context.HttpContext.RequestServices.GetService<IAcquisitionAvailability>();
        if (availability is not { IsAvailable: false } || !Acquires(context.HttpContext.Request))
        {
            return await next(context);
        }

        return Results.Json(
            new
            {
                error = availability.Reason,
                message = "This installation has no download engine, so it cannot find or download media.",
            },
            statusCode: StatusCodes.Status409Conflict);
    }

    /// <summary>Whether a request is one that asks for media to be acquired, or acts on a download.</summary>
    internal static bool Acquires(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            return false;
        }

        var path = request.Path.Value?.TrimEnd('/') ?? string.Empty;

        // Asking for a title, and approving one, both end in a search nobody can complete.
        if (HttpMethods.IsPost(request.Method) && path.Equals("/api/requests", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.StartsWith("/api/downloads", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HttpMethods.IsPost(request.Method)
            && (path.StartsWith("/api/requests/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/monitoring/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/decision/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/acquisition/", StringComparison.OrdinalIgnoreCase))
            && ActionSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }
}
