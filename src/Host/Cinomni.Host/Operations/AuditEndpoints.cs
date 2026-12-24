using Cinomni.Operations.Audit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations;

/// <summary>
/// The activity log: who changed what, newest first. Administrative actions and setting changes come
/// in one list, paged by a cursor. A line names an actor by id and never carries a secret: the writer
/// only accepts what its caller names, and a secret setting shows a fingerprint.
/// </summary>
internal static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/audit", async (
            int? limit,
            string? cursor,
            [FromServices] AdminAuditQuery query,
            CancellationToken cancellationToken) =>
        {
            var page = await query.ListAsync(limit, cursor, cancellationToken);
            return page is null
                ? Results.Json(
                    new { error = "audit.bad_cursor", message = "The cursor is not one this server issued." },
                    statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok(new
                {
                    items = page.Items.Select(line => new
                    {
                        id = line.Id.ToString(),
                        at = line.At,
                        actorId = line.ActorId?.ToString(),
                        source = line.Source,
                        action = line.Action,
                        subjectType = line.SubjectType,
                        subjectId = line.SubjectId,
                        subjectLabel = line.Source == "setting" ? SettingNames.Of(line.SubjectId!) : line.SubjectLabel,
                        outcome = line.Outcome,
                        detail = line.Detail,
                    }),
                    nextCursor = page.NextCursor,
                });
        });

        return group;
    }
}
