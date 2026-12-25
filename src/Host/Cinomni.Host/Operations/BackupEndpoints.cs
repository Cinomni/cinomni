using System.Security.Claims;
using Cinomni.Kernel.Security;
using Cinomni.Operations.Backup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Cinomni.Host.Operations;

/// <summary>
/// Backups over HTTP: what the installation has, whether the last attempt worked and what to do if it
/// did not, a manual backup, and a check of a set.
/// <para>
/// There is no download here and there never will be. A dump carries password verifiers, session token
/// hashes and delivery-channel addresses, so a single authorization slip on a download route would hand
/// over the installation. Nothing in a response is a path, a connection detail or a message that could
/// name either: failures are reported as a code and a fixed sentence of advice.
/// </para>
/// </summary>
internal static class BackupEndpoints
{
    public static RouteGroupBuilder MapBackupEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/backup", async (
            [FromServices] BackupAdministration backups,
            CancellationToken cancellationToken) =>
            Results.Ok(await backups.StatusAsync(cancellationToken)));

        // Accepted, not Ok: a dump runs for as long as it takes and never occupies the request or the
        // command worker. The caller polls GET /backup for the outcome. With acceptFolder the administrator
        // confirms that the backup folder is new or was emptied on purpose; without it, a folder that holds none
        // of the recorded backups is taken for a drive that is not mounted.
        group.MapPost("/backup", async (
            [FromQuery] bool? acceptFolder,
            ClaimsPrincipal principal,
            [FromServices] BackupService service,
            [FromServices] ManualBackupRunner runner,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            if (runner.IsRunning
                || await service.IsRunningAsync(cancellationToken)
                || !runner.TryStart(viewer.UserId, acceptFolder ?? false))
            {
                return Results.Json(
                    new { error = BackupService.InProgressCode, message = "A backup is already running. Wait for it to finish." },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Accepted("/api/operations/backup", new { started = true });
        });

        group.MapPost("/backup/{name}/verify", async (
            string name,
            ClaimsPrincipal principal,
            [FromServices] BackupAdministration backups,
            CancellationToken cancellationToken) =>
        {
            if (Viewer.From(principal) is not { } viewer)
            {
                return Results.Unauthorized();
            }

            var result = await backups.VerifyAsync(name, viewer.UserId, cancellationToken);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.Json(
                    new { error = result.Error.Code, message = result.Error.Message },
                    statusCode: StatusCodes.Status404NotFound);
        });

        return group;
    }
}
