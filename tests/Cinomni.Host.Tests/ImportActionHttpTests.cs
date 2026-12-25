using System.Net;
using System.Text.Json;
using Cinomni.Catalog.Contracts;
using Cinomni.Downloads.Application;
using Cinomni.Downloads.Engine;
using Cinomni.Identity.Contracts;
using Cinomni.Import.Contracts;
using Cinomni.Import.Messaging;
using Cinomni.Import.Persistence;
using Cinomni.Kernel.Failures;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// What an administrator reads about an import that did not finish and does about it, over the composition
/// the Host itself builds: every answer has its own status and envelope, what was asked is queued once and
/// recorded with who asked, and nobody else can ask. What each action then does is proved in the Import suite.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class ImportActionHttpTests : IAsyncLifetime
{
    private static readonly Failure DiskFull = new(
        "The library disk does not have enough free space.", FailureClass.Environment, ImportReasons.StorageLow);

    private InstallationTestHost _host = null!;
    private Guid _administrator;
    private string _token = null!;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync("cinomni_test_import_actions_http");
        (_administrator, _token) = await _host.SignInAsync("operator", UserRole.Administrator);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_waiting_import_says_what_it_waits_for_and_what_can_be_done()
    {
        var id = await WaitingAsync();

        var job = await ReadJobAsync(id);

        Assert.Equal("Pending", Text(job, "state"));
        Assert.Equal(DiskFull.Reason, Text(job, "reason"));
        Assert.Equal(ImportReasons.StorageLow, Text(job, "reasonCode"));
        Assert.Equal("Environment", Text(job, "failureClass"));
        Assert.Equal(1, job.GetProperty("deferrals").GetInt32());
        Assert.True(job.GetProperty("nextAttemptAt").GetDateTimeOffset() > job.GetProperty("waitingSince").GetDateTimeOffset());
        Assert.Equal(["Retry", "Discard"], job.GetProperty("actions").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task A_retry_is_queued_once_and_recorded_with_who_asked_for_it()
    {
        var id = await WaitingAsync();

        // Twice, as a double click does.
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(id, "retry")).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(id, "retry")).Status);

        await using var scope = _host.Services.CreateAsyncScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Equal(1, await operations.Commands.CountAsync(c => c.CommandType == ImportCommandNames.RetryImportByHand));
        var entry = await operations.AdminAudit.SingleAsync(a => a.Action == "import.retried");
        Assert.Equal(_administrator, entry.ActorId);
        Assert.Equal(id.ToString(), entry.SubjectId);
    }

    [Fact]
    public async Task Saying_what_a_file_is_needs_a_file_of_the_import_and_the_title_it_is_for()
    {
        var (id, film) = await RejectedAsync();
        Assert.Contains("Rematch", (await ReadJobAsync(id)).GetProperty("actions").EnumerateArray().Select(a => a.GetString()));

        await AssertRefusedAsync(id, "rematch", new { }, HttpStatusCode.BadRequest, "import.no_files");
        await AssertRefusedAsync(
            id, "rematch", new { files = new[] { new { seq = 7, unitIds = new[] { film } } } }, HttpStatusCode.BadRequest, "import.unknown_file");
        await AssertRefusedAsync(
            id, "rematch", new { files = new[] { new { seq = 0, unitIds = new[] { Guid.NewGuid() } } } }, HttpStatusCode.BadRequest, "import.invalid_units");

        var accepted = await PostAsync(id, "rematch", new { files = new[] { new { seq = 0, unitIds = new[] { film } } } });
        Assert.Equal(HttpStatusCode.Accepted, accepted.Status);
    }

    [Fact]
    public async Task Discarding_needs_an_answer_about_the_files()
    {
        var id = await WaitingAsync();

        // A body that says nothing about them must not be read as either answer.
        await AssertRefusedAsync(id, "discard", new { }, HttpStatusCode.BadRequest, "import.delete_files_required");
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(id, "discard", new { deleteFiles = false })).Status);
    }

    [Fact]
    public async Task An_import_that_is_not_there_or_already_finished_says_so()
    {
        await AssertRefusedAsync(Guid.NewGuid(), "retry", null, HttpStatusCode.NotFound, "import.not_found");

        var finished = await FinishedAsync();
        await AssertRefusedAsync(finished, "retry", null, HttpStatusCode.Conflict, "import.already_imported");
        await AssertRefusedAsync(finished, "discard", new { deleteFiles = true }, HttpStatusCode.Conflict, "import.already_imported");
        Assert.Empty((await ReadJobAsync(finished)).GetProperty("actions").EnumerateArray());
    }

    [Fact]
    public async Task A_release_that_waits_for_the_engine_is_listed_with_its_reason()
    {
        var attempt = Guid.NewGuid();
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DownloadService>().RecordWaitingAsync(
                attempt, Guid.NewGuid(), Guid.NewGuid(), HandOffFailures.EngineUnavailable, DateTimeOffset.UtcNow.AddMinutes(1));
        }

        using var response = await _host.SendAsync(HttpMethod.Get, "/api/downloads/waiting", _token);
        var waiting = Assert.Single((await BodyAsync(response)).EnumerateArray());

        Assert.Equal(attempt.ToString(), Text(waiting, "attemptId"));
        Assert.Contains("downloads.engine_unavailable", waiting.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_member_of_the_household_reaches_none_of_it()
    {
        var id = await WaitingAsync();
        var (_, member) = await _host.SignInAsync("viewer", UserRole.Member);

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Post, $"/api/imports/{id}/retry"),
            (HttpMethod.Post, $"/api/imports/{id}/rematch"),
            (HttpMethod.Post, $"/api/imports/{id}/discard"),
            (HttpMethod.Get, "/api/downloads/waiting"),
        })
        {
            using var asMember = await _host.SendAsync(method, path, member, method == HttpMethod.Post ? new { } : null);
            Assert.Equal(HttpStatusCode.Forbidden, asMember.StatusCode);
            using var anonymous = await _host.SendAsync(method, path, token: null, method == HttpMethod.Post ? new { } : null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
    }

    // -- arranging -------------------------------------------------------------------------------

    private Task<Guid> WaitingAsync() => SaveAsync(NewJob(Guid.NewGuid()), job => job.Defer(DiskFull, DateTimeOffset.UtcNow));

    /// <summary>An import whose one file was turned down, for a film the catalog knows.</summary>
    private async Task<(Guid JobId, Guid FilmId)> RejectedAsync()
    {
        Guid film;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var added = await scope.ServiceProvider.GetRequiredService<ICatalogCommands>().AddMovieAsync("Paper Lantern", 2004, []);
            film = added.Value.Value;
        }

        var id = await SaveAsync(NewJob(film), job =>
        {
            MatchOneFile(job);
            job.Reject("The file is smaller than a film.", DateTimeOffset.UtcNow);
        });
        return (id, film);
    }

    private Task<Guid> FinishedAsync() => SaveAsync(NewJob(Guid.NewGuid()), job =>
    {
        var now = DateTimeOffset.UtcNow;
        var match = MatchOneFile(job);
        job.Approve(now);
        job.PlanOperation(match, FileOperationType.Hardlink, "/data/library/film.mkv").MarkVerified();
        match.MarkOperated("/data/library/film.mkv");
        job.MarkOperated(now);
        match.MarkProbed(MediaInfo.Empty);
        job.Register(now);
    });

    private static ImportJob NewJob(Guid workId) => ImportJob.Create(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), workId, Guid.NewGuid(), "/data/downloads/film", DateTimeOffset.UtcNow);

    private static ImportFileMatch MatchOneFile(ImportJob job)
    {
        job.BeginMatching(DateTimeOffset.UtcNow);
        return job.RecordMatch("/data/downloads/film/film.mkv", 1000, "hash", DateTimeOffset.UtcNow);
    }

    private async Task<Guid> SaveAsync(ImportJob job, Action<ImportJob> happen)
    {
        happen(job);
        await using var scope = _host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        database.Jobs.Add(job);
        await database.SaveChangesAsync();
        return job.Id;
    }

    // -- asking ----------------------------------------------------------------------------------

    private async Task<(HttpStatusCode Status, JsonElement? Body)> PostAsync(Guid id, string action, object? body = null)
    {
        using var response = await _host.SendAsync(HttpMethod.Post, $"/api/imports/{id}/{action}", _token, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonDocument.Parse(text).RootElement);
    }

    private async Task AssertRefusedAsync(Guid id, string action, object? body, HttpStatusCode status, string error)
    {
        var answer = await PostAsync(id, action, body);
        Assert.Equal(status, answer.Status);
        Assert.Equal(error, Text(answer.Body!.Value, "error"));
        Assert.NotEmpty(Text(answer.Body.Value, "message")!);
    }

    private async Task<JsonElement> ReadJobAsync(Guid id)
    {
        using var response = await _host.SendAsync(HttpMethod.Get, $"/api/imports/{id}", _token);
        return (await BodyAsync(response)).GetProperty("job");
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();
}
