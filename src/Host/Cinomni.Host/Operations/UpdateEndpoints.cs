using System.Globalization;
using Cinomni.Host.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations;

/// <summary>
/// The check for new releases over HTTP: where this installation stands, and a check by hand. Turning it on
/// and choosing the channel is the setting <c>updates.channel</c>, changed and audited like every other.
/// There is no route that installs anything, and there will not be one here.
/// </summary>
internal static class UpdateEndpoints
{
    public static RouteGroupBuilder MapUpdateEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/updates", async ([FromServices] ReleaseCheck check, CancellationToken cancellationToken) =>
            Results.Ok(ToDto(await check.StatusAsync(cancellationToken))));

        group.MapPost("/updates/check", async (
            HttpContext context,
            [FromServices] ReleaseCheck check,
            [FromServices] IHostApplicationLifetime lifetime) =>
        {
            // Not the request's own token: once GitHub has been asked, its answer is worth keeping even if
            // the page that asked is gone. The check bounds its own time.
            var stopping = lifetime.ApplicationStopping;
            var outcome = await check.RunAsync(scheduled: false, stopping);
            return outcome switch
            {
                CheckOutcome.Asked => Results.Ok(ToDto(await check.StatusAsync(stopping))),
                CheckOutcome.Off => Refuse(
                    StatusCodes.Status409Conflict,
                    "updates.off",
                    "The check for new releases is off. Choose a channel in Settings first."),
                _ => TooSoon(context, await check.WaitAsync(stopping)),
            };
        });

        return group;
    }

    private static IResult TooSoon(HttpContext context, TimeSpan wait)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        var minutes = (int)Math.Ceiling(seconds / 60d);
        return Refuse(
            StatusCodes.Status429TooManyRequests,
            "updates.too_soon",
            $"GitHub was asked a short while ago. Try again in {minutes} {(minutes == 1 ? "minute" : "minutes")}.");
    }

    private static IResult Refuse(int status, string error, string message) =>
        Results.Json(new { error, message }, statusCode: status);

    private static object ToDto(UpdateStatus status) => new
    {
        channel = status.Channel.ToString(),
        state = status.State.ToString(),
        installed = status.Installed,
        newest = status.Newest is { } newest
            ? new { version = newest.Version.ToString(), publishedAt = newest.PublishedAt, notesUrl = newest.NotesUrl }
            : null,
        lastAttemptAt = status.LastAttemptAt,
        lastSuccessAt = status.LastSuccessAt,
        failure = status.FailureReason is { } reason ? new { reason, status = status.FailureStatus } : null,
        nextCheckAt = status.NextCheckAt,
    };
}
