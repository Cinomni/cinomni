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
        IndexerSwitch indexer)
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
            engine.Advance(Math.Clamp(body.Fraction, 0.0, 1.0));
            return Results.Ok(new { held = engine.HeldCount });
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

        // Facts that live on disk or in the engine, which the product shows only indirectly.
        control.MapGet("/state", (IConfiguration configuration) => Results.Ok(new
        {
            engine = new { held = engine.HeldCount, adds = engine.AddCount, hold = engine.Hold },
            providerDown = provider.IsDown,
            indexerStalled = indexer.Stalled,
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

    private sealed record AdvanceBody(double Fraction);
}
