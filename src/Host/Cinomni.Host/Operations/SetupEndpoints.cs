using System.Security.Claims;
using Cinomni.Kernel.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations;

/// <summary>
/// The first-run checklist: what is left to set up, worked out from what the installation holds, and the
/// operator's decision to leave a step, or the whole acquisition side, for later or for good.
/// </summary>
internal static class SetupEndpoints
{
    public static RouteGroupBuilder MapSetupEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/setup", async (
            [FromServices] SetupChecklist checklist,
            CancellationToken cancellationToken) =>
            Results.Ok(ToDto(await checklist.ReadAsync(cancellationToken))));

        group.MapPut("/setup/{step}", async (
            string step,
            SetupDecisionRequest request,
            ClaimsPrincipal principal,
            [FromServices] SetupChecklist checklist,
            CancellationToken cancellationToken) =>
        {
            if (step != SetupChecklist.PlaybackOnlyId && !SetupChecklist.IsStep(step))
            {
                return Results.Json(
                    new { error = "setup.unknown_step", message = "There is no such step." },
                    statusCode: StatusCodes.Status404NotFound);
            }

            if (request.Skipped && step != SetupChecklist.PlaybackOnlyId && !SetupChecklist.IsSkippable(step))
            {
                return Results.Json(
                    new { error = "setup.not_skippable", message = "This step cannot be skipped." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await checklist.DecideAsync(step, request.Skipped, Viewer.From(principal)?.UserId, cancellationToken);
            return Results.Ok(ToDto(await checklist.ReadAsync(cancellationToken)));
        });

        return group;
    }

    private static object ToDto(SetupView view) => new
    {
        playbackOnly = view.PlaybackOnly,
        playbackOnlyByConfiguration = view.PlaybackOnlyByConfiguration,
        complete = view.Complete,
        steps = view.Steps.Select(s => new
        {
            id = s.Id,
            state = s.State,
            reason = s.Reason,
            link = s.Link,
            group = s.Group,
            skippable = s.Skippable,
        }),
    };
}

/// <param name="Skipped"><c>true</c> to leave the step, <c>false</c> to take it up again.</param>
public sealed record SetupDecisionRequest(bool Skipped);
