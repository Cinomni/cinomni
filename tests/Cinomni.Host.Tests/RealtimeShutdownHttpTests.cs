using Cinomni.Identity;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Identity.Persistence;
using Cinomni.Operations;
using Cinomni.Operations.Persistence;
using Cinomni.RealTime.Api;
using Cinomni.RealTime.Streaming;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cinomni.Host.Tests;

/// <summary>
/// A browser that is open when the Host is stopped holds the live stream open. Kestrel waits for every
/// request to finish before it exits, so a stream that ignored the shutdown made each stop last the whole
/// shutdown timeout (thirty seconds) and, under a container's shorter grace period, ended in a kill.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class RealtimeShutdownHttpTests
{
    private const string Database = "cinomni_test_host_realtime_shutdown";

    [Fact]
    public async Task An_open_stream_ends_when_the_application_is_stopping()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddOperations(RateLimitHttpTestHost.ConnectionStringFor(Database));
        builder.Services.AddIdentityModule();
        builder.Services.AddIdentityAuthentication();
        builder.Services.AddSingleton<RealtimeHub>();
        var app = builder.Build();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<OperationsDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRealtimeEndpoints();
        await app.StartAsync();

        string token;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var admin = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>()
                .CreateAdminAsync("owner", "correct-horse");
            token = (await scope.ServiceProvider.GetRequiredService<ISessionService>().IssueAsync(admin.Value)).Token;
        }

        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/realtime/stream");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.True(response.IsSuccessStatusCode);

        await using var body = await response.Content.ReadAsStreamAsync();
        var reading = new StreamReader(body).ReadToEndAsync();
        await Task.Delay(300);
        Assert.False(reading.IsCompleted, "The stream should still be open before the application stops.");

        app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        var finished = await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reading, finished);

        await app.StopAsync();
        await app.DisposeAsync();
    }
}
