using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.E2E.Host;

/// <summary>
/// The control surface of the test host: how a journey changes the fake world and reads what the
/// product itself does not expose (what is on disk, what the engine holds). It exists in this process
/// only. It is not mapped by the real Host, so the authorization test that enumerates that Host's
/// endpoints never sees it, and every route refuses a caller that is not on the loopback interface.
/// </summary>
internal static class ControlEndpoints
{
    public static void MapE2EControl(
        this WebApplication app,
        FixtureTorrentEngine engine,
        ProviderSwitch provider,
        IndexerSwitch indexer,
        StallSwitch walks,
        ShiftableClock clock,
        CopySwitch copies,
        StallSwitch landings)
    {
        var control = app.MapGroup("/__e2e").AddEndpointFilter(LoopbackOnly);

        // Freeze transfers where they are, or let them run again. While held, only /advance moves them.
        control.MapPost("/engine/hold", (HoldBody body) =>
        {
            engine.Hold = body.Hold;
            return Results.Ok(new { hold = engine.Hold });
        });

        control.MapPost("/engine/advance", (AdvanceBody body) =>
        {
            engine.Advance(Math.Clamp(body.Fraction, 0.0, 1.0), body.Release);
            return Results.Ok(new { held = engine.HeldCount });
        });

        // The staged files of every transfer go from disk while the engine still lists them: a payload that was lost.
        control.MapPost("/engine/lose-payload", () => Results.Ok(new { removed = engine.LosePayload() }));

        // What a transfer has given back since it finished, which a real engine counts and this one is told.
        control.MapPost("/engine/seeded", (SeededBody body) =>
        {
            engine.SetSeeded(body.Release, body.Uploaded, body.Seconds);
            return Results.Ok();
        });

        // The engine starts again with nothing in it, as one whose container was made anew does. The files stay.
        control.MapPost("/engine/forget", () => Results.Ok(new { forgotten = engine.Forget() }));

        // Library scans stand still a few entries into their walk, or run on.
        control.MapPost("/library/stall", (StallBody body) =>
        {
            walks.Set(body.Stall);
            return Results.Ok(new { stalled = walks.Stalled });
        });

        control.MapPost("/provider/down", () =>
        {
            provider.Set(true);
            return Results.Ok(new { providerDown = true });
        });

        control.MapPost("/provider/up", () =>
        {
            provider.Set(false);
            return Results.Ok(new { providerDown = false });
        });

        control.MapPost("/indexer/stall", () =>
        {
            indexer.Set(true);
            return Results.Ok(new { indexerStalled = true });
        });

        control.MapPost("/indexer/unstall", () =>
        {
            indexer.Set(false);
            return Results.Ok(new { indexerStalled = false });
        });

        // Time passes: every wait the modules compute is arithmetic on this clock. Only forward.
        control.MapPost("/clock/advance", (ClockBody body) =>
        {
            clock.Advance(TimeSpan.FromMinutes(Math.Clamp(body.Minutes, 0, 24 * 60)));
            return Results.Ok(new { offsetMinutes = clock.Offset.TotalMinutes });
        });

        // The scheduler runs on the real clock, so a job that is only due in a quarter of an hour is made due
        // now: the quarter of an hour having gone by. Only the named job moves.
        control.MapPost("/scheduler/due", async (JobBody body, OperationsDbContext operations) =>
        {
            var moved = await operations.ScheduledJobs
                .Where(j => j.Name == body.Job)
                .ExecuteUpdateAsync(set => set.SetProperty(j => j.NextDue, DateTimeOffset.UtcNow));
            return moved == 0 ? Results.NotFound() : Results.Ok(new { job = body.Job });
        });

        // Imports copy instead of linking, as they do when the library is on another disk than the downloads.
        control.MapPost("/import/copy-only", (CopyBody body) =>
        {
            copies.Set(body.CopyOnly);
            return Results.Ok(new { copyOnly = copies.CopyOnly });
        });

        // An import stands still once a file of it has landed, before it goes on to the next one.
        control.MapPost("/import/stall", (StallBody body) =>
        {
            landings.Set(body.Stall);
            return Results.Ok(new { stalled = landings.Stalled });
        });

        // Facts that live on disk or in the engine, which the product shows only indirectly.
        control.MapGet("/state", (IConfiguration configuration) => Results.Ok(new
        {
            engine = new
            {
                held = engine.HeldCount,
                adds = engine.AddCount,
                addsByRelease = engine.AddsByRelease,
                // Adds that arrived with the checkpoint the platform stored, as opposed to from the release's URL again.
                resumedAdds = engine.ResumedAddCount,
                hold = engine.Hold,
                payloadFiles = engine.PayloadFileCount,
            },
            walks = new { stalled = walks.Stalled, waiting = walks.Waiting },
            landings = new { stalled = landings.Stalled, waiting = landings.Waiting },
            providerDown = provider.IsDown,
            providerCalls = provider.Calls,
            indexerStalled = indexer.Stalled,
            indexerCalls = indexer.Calls,
            clockOffsetMinutes = clock.Offset.TotalMinutes,
            copyOnly = copies.CopyOnly,
            transcodeEntries = CountEntries(configuration["Playback:TranscodeRoot"]),
            libraryFiles = CountFiles(configuration["Import:LibraryRoot"]),
        }));
    }

    private static async ValueTask<object?> LoopbackOnly(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var address = context.HttpContext.Connection.RemoteIpAddress;
        return address is not null && System.Net.IPAddress.IsLoopback(address)
            ? await next(context)
            : Results.NotFound();
    }

    private static int CountEntries(string? directory) =>
        directory is not null && Directory.Exists(directory)
            ? Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories).Count()
            : 0;

    private static int CountFiles(string? directory) =>
        directory is not null && Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count()
            : 0;

    private sealed record HoldBody(bool Hold);

    private sealed record StallBody(bool Stall);

    private sealed record AdvanceBody(double Fraction, string? Release = null);

    private sealed record SeededBody(string Release, long Uploaded, int Seconds);

    private sealed record ClockBody(double Minutes);

    private sealed record JobBody(string Job);

    private sealed record CopyBody(bool CopyOnly);
}
