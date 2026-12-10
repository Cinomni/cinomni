using System.Security.Claims;
using Cinomni.Kernel.Security;
using Cinomni.Playback.Application;
using Cinomni.Playback.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Playback.Api;

/// <summary>
/// The operator's view of the prepared copies: what is queued, what is being made and how far along,
/// what is ready and how much disk it takes, and why any failed — and a way to remove one. Administrator
/// only. No path and nothing FFmpeg wrote leaves the server: both can quote the library's layout.
/// </summary>
public static class PreparedCopyEndpoints
{
    public static IEndpointRouteBuilder MapPreparedCopyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/playback/prepared-copies").RequireAuthorization(AuthorizationPolicies.Administrator);

        group.MapGet("/", async (ClaimsPrincipal principal, PreparedCopyReports reports, CancellationToken cancellationToken) =>
            Viewer.From(principal) is { } viewer
                ? Results.Ok(await reports.ListAsync(viewer, cancellationToken))
                : Results.Unauthorized());

        group.MapDelete("/{id:guid}", async (Guid id, PlaybackDbContext dbContext, PreparedCopies copies, CancellationToken cancellationToken) =>
        {
            var state = await dbContext.PreparedCopies.AsNoTracking()
                .Where(c => c.Id == id)
                .Select(c => (PreparedCopyState?)c.State)
                .FirstOrDefaultAsync(cancellationToken);
            if (state is null or PreparedCopyState.Removed)
            {
                return Results.NotFound();
            }

            // The worker owns a copy while it converts it; removing the files under it would only make it
            // fail. It goes back in the queue between passes, and can be removed then.
            if (state == PreparedCopyState.Preparing)
            {
                return Results.Conflict(new
                {
                    error = "playback.prepared_copy_busy",
                    message = "This copy is being prepared right now. Turn Prepared copies off to stop it, then remove it.",
                });
            }

            return await copies.RemoveAsync(id, "An administrator removed it.", cancellationToken)
                ? Results.NoContent()
                : Results.Conflict(new
                {
                    error = "playback.prepared_copy_busy",
                    message = "This copy changed while it was being removed. Refresh and try again.",
                });
        });

        return endpoints;
    }
}
