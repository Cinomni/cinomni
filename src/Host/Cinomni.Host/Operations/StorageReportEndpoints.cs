using Cinomni.Host.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations;

/// <summary>
/// The storage report: free space and size of every area the installation writes to, what Cinomni itself
/// holds in each, and the recycle folder and prepared copies on their own. Labels and numbers only — a
/// storage path is a private layout and never leaves in a response.
/// <para>
/// The sizes come from a walk that runs off the request path on a slow cadence; a request reads the last
/// one. <c>POST /storage/refresh</c> asks for a new walk and answers at once.
/// </para>
/// </summary>
internal static class StorageReportEndpoints
{
    public static RouteGroupBuilder MapStorageReport(this RouteGroupBuilder group)
    {
        group.MapGet("/storage", (
            [FromServices] StorageGuard guard,
            [FromServices] StorageSimulation simulation,
            [FromServices] StorageUsageService usage,
            [FromServices] TimeProvider clock) =>
            Results.Ok(StorageReport.Build(guard, simulation, usage, clock)));

        group.MapPost("/storage/refresh", (
            [FromServices] StorageUsageService usage,
            [FromServices] IHostApplicationLifetime lifetime) =>
        {
            // Accepted, not Ok: the walk reads every file's metadata and runs where a request cannot be
            // held open for it. One already running is the answer to this one too.
            usage.Start(lifetime.ApplicationStopping);
            return Results.Accepted("/api/operations/storage", new { running = true });
        });

        return group;
    }
}
