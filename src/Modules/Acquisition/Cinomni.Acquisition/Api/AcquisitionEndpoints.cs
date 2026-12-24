using System.Security.Claims;
using Cinomni.Acquisition.Contracts;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Acquisition.Api;

/// <summary>
/// HTTP surface of the Acquisition module: observe the persistent goals and their attempt/history
/// trail. Goals are driven by events (MonitoringEnabled, ReleaseSelected); the one write is an
/// administrator asking a goal to try again.
/// </summary>
public static class AcquisitionEndpoints
{
    public static IEndpointRouteBuilder MapAcquisitionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/acquisition").RequireAuthorization(AuthorizationPolicies.Administrator);

        group.MapGet("/intents", async (IAcquisitionQuery query, CancellationToken cancellationToken) =>
            Results.Ok((await query.ListAsync(cancellationToken)).Select(ToSummaryDto)));

        // The paged twin of the route above: ?state= may be given several times, and none means every goal.
        group.MapGet("/intents/page", async (
            string[]? state, int? offset, int? limit, IAcquisitionQuery query, CancellationToken cancellationToken) =>
        {
            if (!TryParseStates(state ?? [], out var states))
            {
                return Results.Json(
                    new { error = "acquisition.invalid_filter", message = "state takes the name of a goal's state." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var page = await query.PageAsync(states, offset ?? 0, limit ?? IntentPaging.DefaultPageSize, cancellationToken);
            return Results.Ok(new
            {
                items = page.Items.Select(ToSummaryDto),
                total = page.Total,
                offset = page.Offset,
                limit = page.Limit,
            });
        });

        // The goals that something else names: a transfer, or a release waiting to start.
        group.MapGet("/intents/by-ids", async (Guid[]? ids, IAcquisitionQuery query, CancellationToken cancellationToken) =>
        {
            var requested = ids ?? [];
            return requested.Length > IntentPaging.MaxIds
                ? Results.UnprocessableEntity(new
                {
                    error = "acquisition.too_many",
                    message = $"At most {IntentPaging.MaxIds} goals may be asked for at once.",
                })
                : Results.Ok((await query.GetByIdsAsync(requested, cancellationToken)).Select(ToSummaryDto));
        });

        group.MapGet("/intents/{id:guid}",
            async (Guid id, IAcquisitionQuery query, CancellationToken cancellationToken) =>
            {
                var detail = await query.GetAsync(id, cancellationToken);
                return detail is null ? Results.NotFound() : Results.Ok(ToDetailDto(detail));
            });

        group.MapPost("/intents/{id:guid}/retry",
            async (Guid id, IAcquisitionCommands commands, IAdminAudit audit, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
            {
                var result = await commands.RetryAsync(id, cancellationToken);
                if (result.IsSuccess)
                {
                    await audit.RecordAsync(
                        new AdminAuditEntry(Viewer.From(principal)?.UserId, "acquisition.goal_retried", "goal", id.ToString()),
                        cancellationToken);
                    return Results.Ok(ToSummaryDto(result.Value));
                }

                return Results.Json(
                    new { error = result.Error.Code, message = result.Error.Message },
                    statusCode: result.Error.Code == AcquisitionErrors.IntentNotFound
                        ? StatusCodes.Status404NotFound
                        : StatusCodes.Status409Conflict);
            });

        // Calls off the download or import in progress. The goal looks again by itself later; until then it
        // takes only a release a person chooses. ?excludeRelease=true says the release itself was bad.
        group.MapPost("/intents/{id:guid}/cancel-attempt",
            async (Guid id, bool? excludeRelease, IAcquisitionCommands commands, IAdminAudit audit,
                ClaimsPrincipal principal, CancellationToken cancellationToken) =>
            {
                var result = await commands.CancelAttemptAsync(id, excludeRelease ?? false, cancellationToken);
                if (result.IsSuccess)
                {
                    await audit.RecordAsync(
                        new AdminAuditEntry(
                            Viewer.From(principal)?.UserId, "acquisition.attempt_cancelled", "goal", id.ToString(),
                            Detail: excludeRelease == true ? "release_refused" : null),
                        cancellationToken);
                    return Results.Ok(ToSummaryDto(result.Value));
                }

                return Results.Json(
                    new { error = result.Error.Code, message = result.Error.Message },
                    statusCode: result.Error.Code == AcquisitionErrors.IntentNotFound
                        ? StatusCodes.Status404NotFound
                        : StatusCodes.Status409Conflict);
            });

        return endpoints;
    }

    /// <summary>By name only: a number, or a name that is no state, must not read as "no filter".</summary>
    private static bool TryParseStates(string[] names, out List<IntentState> states)
    {
        states = [];
        foreach (var name in names)
        {
            if (!Enum.GetNames<IntentState>().Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            states.Add(Enum.Parse<IntentState>(name, ignoreCase: true));
        }

        return true;
    }

    private static object ToSummaryDto(AcquisitionIntentSummary intent) => new
    {
        id = intent.Id.ToString(),
        targetId = intent.TargetId,
        workId = intent.WorkId,
        state = intent.State.ToString(),
        attemptCount = intent.AttemptCount,
        maxAttempts = intent.MaxAttempts,
        selectedReleaseGuid = intent.SelectedReleaseGuid,
        lastFailure = intent.LastFailure is null
            ? null
            : new
            {
                reason = intent.LastFailure.Reason,
                @class = intent.LastFailure.Class.ToString(),
                code = intent.LastFailure.Code,
                at = intent.LastFailure.At,
            },
        nextAction = intent.NextAction.ToString(),
        nextActionAt = intent.NextActionAt,
        outsideFailures = intent.OutsideFailures,
    };

    private static object ToDetailDto(AcquisitionIntentDetail detail) => new
    {
        intent = ToSummaryDto(detail.Intent),
        attempts = detail.Attempts.Select(a => new
        {
            id = a.Id.ToString(),
            ordinal = a.Ordinal,
            releaseGuid = a.ReleaseGuid,
            state = a.State.ToString(),
            startedAt = a.StartedAt,
            closedAt = a.ClosedAt,
            failureReason = a.FailureReason,
            failureClass = a.FailureClass?.ToString(),
            failureCode = a.FailureCode,
            release = a.Release is null
                ? null
                : new
                {
                    title = a.Release.Title,
                    indexerName = a.Release.IndexerName,
                    seeders = a.Release.Seeders,
                    leechers = a.Release.Leechers,
                },
        }),
        history = detail.History.Select(h => new
        {
            seq = h.Seq,
            from = h.From.ToString(),
            to = h.To.ToString(),
            trigger = h.Trigger,
            occurredAt = h.OccurredAt,
            note = h.Note,
        }),
    };
}
