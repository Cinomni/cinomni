using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations.Attention;

/// <summary>
/// <c>GET /api/operations/attention</c>: everything that needs a person, in one read. Administrator only
/// through the group it is mapped on. It replaces no other view: the Activity, Imports and Indexers pages
/// still show their own, this is the list that says where to look.
/// </summary>
internal static class AttentionEndpoints
{
    public static RouteGroupBuilder MapAttentionEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/attention", async ([FromServices] AttentionReader reader, TimeProvider clock, CancellationToken cancellationToken) =>
        {
            var items = await reader.ReadAsync(cancellationToken);
            return Results.Ok(new
            {
                generatedAt = clock.GetUtcNow(),
                count = items.Count,
                counts = items
                    .GroupBy(i => i.Kind, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                items = items.Select(i => new
                {
                    key = i.Key,
                    kind = i.Kind,
                    severity = i.Severity,
                    title = i.Title,
                    cause = i.Cause,
                    code = i.Code,
                    since = i.Since,
                    next = i.Next,
                    nextAt = i.NextAt,
                    action = i.Action is null
                        ? null
                        : new { kind = i.Action.Kind, label = i.Action.Label, target = i.Action.Target },
                }),
            });
        });

        return group;
    }
}
