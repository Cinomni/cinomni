using System.Net;
using System.Text;
using System.Text.Json;
using Cinomni.Identity.Contracts;
using Cinomni.Notifications.Messaging;
using Cinomni.Operations.Messaging;
using Cinomni.Playback.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The household over real HTTP, on the whole installation: an administrator, two members with shelves
/// that do not overlap and different ceilings, and a restricted account. What is hidden from somebody
/// answers exactly as what does not exist, on every route that takes a work, an episode, a file or a
/// session; lists, facets, search, the calendar and the inbox leak nothing; what one account did never
/// shows up in another's progress, history, requests or notifications.
/// </summary>
[Trait("Category", "RequiresDatabase")]
[Collection(MasterKeyCollection.Serial)]
public sealed class HouseholdAccessHttpTests
{
    private const string Database = "cinomni_test_host_household_access";

    private static readonly object Capability = new
    {
        containers = new[] { "matroska" },
        videoCodecs = new[] { "h264" },
        audioCodecs = new[] { "aac" },
    };

    [Fact]
    public async Task Hidden_answers_exactly_like_missing_on_every_route_that_takes_a_work_or_a_file()
    {
        await using var house = await Household.StartAsync($"{Database}_hidden");
        var viewers = new[] { house.Ana, house.Bea, house.Kid };
        var checks = 0;

        foreach (var viewer in viewers)
        {
            foreach (var hidden in house.HiddenFrom(viewer))
            {
                var missingWork = Guid.NewGuid();
                var missingAsset = Guid.NewGuid();
                var assetId = hidden.AssetId ?? missingAsset;

                // One entry per route: how to ask about the hidden thing, and about something that is not there.
                var probes = new List<(string Name, Func<Guid, Guid, Task<HttpResponseMessage>> Ask)>
                {
                    ("work", (work, _) => house.GetAsync(viewer, $"/api/catalog/works/{work}")),
                    ("seasons", (work, _) => house.GetAsync(viewer, $"/api/catalog/works/{work}/seasons")),
                    ("episodes", (work, _) => house.GetAsync(viewer, $"/api/catalog/works/{work}/seasons/1/episodes")),
                    ("episode", (work, _) => house.GetAsync(viewer, $"/api/catalog/works/{work}/episodes/{Guid.Empty}")),
                    ("target", (work, _) => house.GetAsync(viewer, $"/api/monitoring/works/{work}/target")),
                    ("targets", (work, _) => house.GetAsync(viewer, $"/api/monitoring/works/{work}/targets")),
                    ("next-up", (work, _) => house.GetAsync(viewer, $"/api/playback/next-up/{work}")),
                    ("asset", (_, asset) => house.GetAsync(viewer, $"/api/library/assets/{asset}")),
                    ("subtitles", (_, asset) => house.GetAsync(viewer, $"/api/subtitles/assets/{asset}")),
                    ("progress", (_, asset) => house.GetAsync(viewer, $"/api/playback/progress/{asset}")),
                    ("progress-batch", (_, asset) => house.GetAsync(viewer, $"/api/playback/progress?assetIds={asset}")),
                    ("next-after", (_, asset) => house.GetAsync(viewer, $"/api/playback/next-after/{asset}")),
                    ("previous-before", (_, asset) => house.GetAsync(viewer, $"/api/playback/previous-before/{asset}")),
                    ("start", (_, asset) => house.SendAsync(viewer, HttpMethod.Post, "/api/playback/sessions", new { assetId = asset, capability = Capability })),
                    ("mark-watched", (_, asset) => house.SendAsync(viewer, HttpMethod.Put, $"/api/playback/progress/{asset}/watched", new { played = true })),
                    ("mark-batch", (_, asset) => house.SendAsync(viewer, HttpMethod.Post, "/api/playback/progress/watched", new { assetIds = new[] { asset }, played = true })),
                    ("watch-states", (work, _) => house.GetAsync(viewer, $"/api/playback/watch-states?workIds={work}")),
                    ("by-external", (_, _) => house.GetAsync(viewer, $"/api/catalog/works/by-external/Tmdb/{hidden.ExternalId}")),
                };

                foreach (var (name, ask) in probes)
                {
                    using var hiddenAnswer = await ask(hidden.Id, assetId);
                    using var missingAnswer = name == "by-external"
                        ? await house.GetAsync(viewer, "/api/catalog/works/by-external/Tmdb/987654321")
                        : await ask(missingWork, missingAsset);

                    var shown = await Normalized(hiddenAnswer, hidden.Id, assetId, hidden.ExternalId);
                    var absent = await Normalized(missingAnswer, missingWork, missingAsset, "987654321");
                    Assert.True(
                        shown == absent,
                        $"{viewer.Username} asking about '{hidden.Title}' through {name}:{Environment.NewLine}hidden:  {shown}{Environment.NewLine}missing: {absent}");
                    checks++;
                }
            }
        }

        Assert.True(checks > 100, "the walk covered fewer routes than expected");

        // The same walk as the administrator finds the work: the probe is not just comparing two failures.
        using var found = await house.GetAsync(house.Admin, $"/api/catalog/works/{house.ShelfBFilm.Id}");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
    }

    [Fact]
    public async Task A_session_started_while_visible_reads_as_missing_once_the_title_is_hidden()
    {
        await using var house = await Household.StartAsync($"{Database}_session");
        using var started = await house.SendAsync(
            house.Ana, HttpMethod.Post, "/api/playback/sessions", new { assetId = house.ShelfAFilm.AssetId, capability = Capability });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        string sessionId;
        using (var ticket = await Household.JsonAsync(started))
        {
            sessionId = ticket.RootElement.GetProperty("sessionId").GetString()!;
        }

        using (var own = await house.GetAsync(house.Ana, $"/api/playback/sessions/{sessionId}"))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        }

        // Somebody else's session id is the same as one that does not exist.
        using var theirs = await house.GetAsync(house.Bea, $"/api/playback/sessions/{sessionId}");
        using var none = await house.GetAsync(house.Bea, $"/api/playback/sessions/{Guid.NewGuid()}");
        Assert.Equal(await Normalized(none, Guid.Empty), await Normalized(theirs, Guid.Empty));

        // The shelf is taken from her: the session and the progress she had there are gone from her sight.
        await using (var scope = house.Host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Cinomni.Catalog.Contracts.ICollectionAdministration>()
                .RevokeAsync(new Cinomni.Catalog.Contracts.CollectionId(house.ShelfA), house.Ana.Id);
        }

        using var afterSession = await house.GetAsync(house.Ana, $"/api/playback/sessions/{sessionId}");
        using var afterMissing = await house.GetAsync(house.Ana, $"/api/playback/sessions/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, afterSession.StatusCode);
        Assert.Equal(await Normalized(afterMissing, Guid.Empty), await Normalized(afterSession, Guid.Empty));
    }

    [Fact]
    public async Task Progress_kept_for_a_title_that_has_since_been_hidden_is_not_reported()
    {
        await using var house = await Household.StartAsync($"{Database}_progress");
        var asset = house.ShelfAFilm.AssetId!.Value;

        // Ana marks the film watched while it is hers; the row remembers its work.
        using (var marked = await house.SendAsync(house.Ana, HttpMethod.Put, $"/api/playback/progress/{asset}/watched", new { played = true }))
        {
            Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        }

        using (var visible = await house.GetAsync(house.Ana, $"/api/playback/progress/{asset}"))
        {
            Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
        }

        await using (var scope = house.Host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Cinomni.Catalog.Contracts.ICollectionAdministration>()
                .RevokeAsync(new Cinomni.Catalog.Contracts.CollectionId(house.ShelfA), house.Ana.Id);
        }

        using var single = await house.GetAsync(house.Ana, $"/api/playback/progress/{asset}");
        using var batch = await house.GetAsync(house.Ana, $"/api/playback/progress?assetIds={asset}");
        using var history = await house.GetAsync(house.Ana, "/api/playback/history");
        Assert.Equal(HttpStatusCode.NoContent, single.StatusCode);
        Assert.Equal("[]", (await batch.Content.ReadAsStringAsync()).Trim());
        Assert.DoesNotContain(asset.ToString(), await history.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Lists_facets_search_calendar_and_inbox_name_nothing_the_account_may_not_see()
    {
        await using var house = await Household.StartAsync($"{Database}_lists");

        // Every title announced to the household, so the inbox has something to filter.
        await using (var scope = house.Host.Services.CreateAsyncScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<ICommandQueue>();
            foreach (var work in house.All)
            {
                await queue.EnqueueAsync(
                    new RaiseNotificationCommand(NotificationKind.MediaAvailable, work.Id, null, $"ready:{work.Id}"),
                    idempotencyKey: $"notify:ready:{work.Id}");
            }
        }

        await house.DrainAsync();

        foreach (var viewer in new[] { house.Ana, house.Bea, house.Kid })
        {
            var hidden = house.HiddenFrom(viewer);
            var visible = house.VisibleTo(viewer);
            var seen = new StringBuilder();

            foreach (var uri in new[]
            {
                "/api/catalog/works",
                "/api/catalog/works/page?limit=50",
                "/api/catalog/works/facets",
                "/api/catalog/collections",
                "/api/monitoring/targets?limit=100",
                "/api/monitoring/targets/missing?limit=100",
                "/api/monitoring/calendar",
                "/api/library/assets/",
                "/api/notifications/?limit=100",
                "/api/playback/in-progress",
                "/api/playback/continue",
                "/api/playback/history",
                "/api/requests/",
            }.Concat(hidden.Select(work => $"/api/catalog/works/page?q={Uri.EscapeDataString(work.Title)}"))
             .Concat(hidden.Select(work => $"/api/catalog/works?q={Uri.EscapeDataString(work.Title)}"))
             .Concat(hidden.Select(work => $"/api/library/assets/?workId={work.Id}")))
            {
                using var response = await house.GetAsync(viewer, uri);
                Assert.True(response.IsSuccessStatusCode, $"{viewer.Username} {uri} answered {(int)response.StatusCode}");
                seen.AppendLine(await response.Content.ReadAsStringAsync());
            }

            var everything = seen.ToString();
            foreach (var work in hidden)
            {
                Assert.DoesNotContain(work.Id.ToString(), everything, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(work.Title, everything, StringComparison.OrdinalIgnoreCase);
                if (work.AssetId is { } asset)
                {
                    Assert.DoesNotContain(asset.ToString(), everything, StringComparison.OrdinalIgnoreCase);
                }
            }

            // And the filter is not simply returning nothing.
            using var list = await house.GetAsync(viewer, "/api/catalog/works");
            foreach (var work in visible)
            {
                Assert.Contains(work.Id.ToString(), await list.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            }

            // The facet counts come from the same visible set, so they cannot give a hidden title away.
            using var facets = await house.GetAsync(viewer, "/api/catalog/works/facets");
            using var page = await house.GetAsync(viewer, "/api/catalog/works/page?limit=50");
            using var pageBody = await Household.JsonAsync(page);
            Assert.Equal(visible.Count, pageBody.RootElement.GetProperty("total").GetInt32());
            Assert.True(facets.IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task Relative_paths_are_the_administrators_alone_and_metadata_search_needs_the_right_to_request()
    {
        await using var house = await Household.StartAsync($"{Database}_paths");
        var asset = house.OpenFilm.AssetId;

        using (var asMember = await house.GetAsync(house.Ana, $"/api/library/assets/{asset}"))
        using (var body = await Household.JsonAsync(asMember))
        {
            var version = body.RootElement.GetProperty("versions").EnumerateArray().First();
            Assert.Equal(JsonValueKind.Null, version.GetProperty("relativePath").ValueKind);
            Assert.Equal(JsonValueKind.Null, version.GetProperty("fullPath").ValueKind);
        }

        using (var asAdmin = await house.GetAsync(house.Admin, $"/api/library/assets/{asset}"))
        using (var body = await Household.JsonAsync(asAdmin))
        {
            var version = body.RootElement.GetProperty("versions").EnumerateArray().First();
            Assert.NotEqual(JsonValueKind.Null, version.GetProperty("relativePath").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, version.GetProperty("fullPath").ValueKind);
        }

        // A member who may not request has no use for the provider search; one who may, is not refused for that.
        using var kid = await house.GetAsync(house.Kid, "/api/metadata/search?term=heat&kind=Movie");
        Assert.Equal(HttpStatusCode.Forbidden, kid.StatusCode);
        using var ana = await house.GetAsync(house.Ana, "/api/metadata/search?term=heat&kind=Movie");
        Assert.NotEqual(HttpStatusCode.Forbidden, ana.StatusCode);
    }

    [Fact]
    public async Task What_one_account_did_never_shows_up_in_another_accounts_requests_progress_or_inbox()
    {
        await using var house = await Household.StartAsync($"{Database}_crossing");

        using (var asked = await house.SendAsync(
            house.Ana, HttpMethod.Post, "/api/requests/", new { title = "Heat", year = 1995, provider = "tmdb", externalId = "949" }))
        {
            Assert.Equal(HttpStatusCode.Created, asked.StatusCode);
        }

        // Somebody else asking for the same title is told it is taken, and nothing about who has it.
        using var second = await house.SendAsync(
            house.Bea, HttpMethod.Post, "/api/requests/", new { title = "Heat", year = 1995, provider = "tmdb", externalId = "949" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var refusal = await second.Content.ReadAsStringAsync();
        Assert.DoesNotContain("ana", refusal, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(house.Ana.Id.ToString(), refusal, StringComparison.OrdinalIgnoreCase);

        using (var beasList = await house.GetAsync(house.Bea, "/api/requests/"))
        {
            Assert.Equal("[]", (await beasList.Content.ReadAsStringAsync()).Trim());
        }

        using (var kidAsks = await house.SendAsync(
            house.Kid, HttpMethod.Post, "/api/requests/", new { title = "Heat", provider = "tmdb", externalId = "949" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, kidAsks.StatusCode);
        }

        using (var asAdmin = await house.GetAsync(house.Admin, "/api/requests/"))
        {
            Assert.Contains("\"ana\"", await asAdmin.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // What Ana watched is hers: Bea has no row for the same file, in any of the places it would show.
        var asset = house.OpenFilm.AssetId!.Value;
        using (var marked = await house.SendAsync(house.Ana, HttpMethod.Put, $"/api/playback/progress/{asset}/watched", new { played = true }))
        {
            Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        }

        using (var beaProgress = await house.GetAsync(house.Bea, $"/api/playback/progress/{asset}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, beaProgress.StatusCode);
        }

        using (var beaHistory = await house.GetAsync(house.Bea, "/api/playback/history"))
        {
            Assert.DoesNotContain(asset.ToString(), await beaHistory.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // The outcome of Ana's request is in Ana's inbox and nobody's else — the administrator's included.
        string requestId;
        using (var asAdmin = await house.GetAsync(house.Admin, "/api/requests/"))
        using (var body = await Household.JsonAsync(asAdmin))
        {
            requestId = body.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
        }

        using (var rejected = await house.SendAsync(
            house.Admin, HttpMethod.Post, $"/api/requests/{requestId}/reject", new { reason = "Not this month" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, rejected.StatusCode);
        }

        await house.DrainAsync();

        using (var inbox = await house.GetAsync(house.Ana, "/api/notifications/"))
        {
            var text = await inbox.Content.ReadAsStringAsync();
            Assert.Contains("request-rejected", text, StringComparison.Ordinal);
            Assert.Contains("Not this month", text, StringComparison.Ordinal);
        }

        foreach (var other in new[] { house.Bea, house.Kid, house.Admin })
        {
            using var inbox = await house.GetAsync(other, "/api/notifications/");
            Assert.DoesNotContain("request-rejected", await inbox.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // And Ana sees the verdict, with the reason, on the request itself.
        using var hers = await house.GetAsync(house.Ana, "/api/requests/");
        using var verdict = await Household.JsonAsync(hers);
        var mine = verdict.RootElement.EnumerateArray().Single();
        Assert.Equal("Rejected", mine.GetProperty("status").GetString());
        Assert.Equal("Not this month", mine.GetProperty("decisionNote").GetString());
    }

    [Fact]
    public async Task Disabling_an_account_ends_its_sessions_and_its_playback_and_enabling_does_not_bring_them_back()
    {
        await using var house = await Household.StartAsync($"{Database}_disable");

        using var started = await house.SendAsync(
            house.Ana, HttpMethod.Post, "/api/playback/sessions", new { assetId = house.OpenFilm.AssetId, capability = Capability });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var otherDevice = await house.TokenAsync("ana", InstallationTestHost.Password);

        using (var disabled = await house.SendAsync(
            house.Admin, HttpMethod.Put, $"/api/identity/users/{house.Ana.Id}/disabled", new { disabled = true }))
        {
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        }

        foreach (var token in new[] { house.Ana.Token, otherDevice })
        {
            using var request = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token);
            Assert.Equal(HttpStatusCode.Unauthorized, request.StatusCode);
        }

        // She cannot sign in while it is off, and the refusal is the one anybody gets for a wrong password.
        using var refused = await house.LoginAsync("ana", InstallationTestHost.Password);
        using var wrong = await house.LoginAsync("ana", "not the password at all");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(await refused.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync());

        // What she was watching stops once the event has been relayed, without waiting for the idle sweep.
        await house.DrainAsync();
        await using (var scope = house.Host.Services.CreateAsyncScope())
        {
            var open = await scope.ServiceProvider.GetRequiredService<PlaybackDbContext>().Sessions
                .Where(s => s.UserId == house.Ana.Id && s.State != Cinomni.Playback.Contracts.PlaybackState.Completed
                    && s.State != Cinomni.Playback.Contracts.PlaybackState.Failed)
                .CountAsync();
            Assert.Equal(0, open);
        }

        using (var enabled = await house.SendAsync(
            house.Admin, HttpMethod.Put, $"/api/identity/users/{house.Ana.Id}/disabled", new { disabled = false }))
        {
            Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        }

        // Back on, the old tokens are still dead; a fresh sign-in is what works.
        foreach (var token in new[] { house.Ana.Token, otherDevice })
        {
            using var request = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token);
            Assert.Equal(HttpStatusCode.Unauthorized, request.StatusCode);
        }

        var fresh = await house.TokenAsync("ana", InstallationTestHost.Password);
        using var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", fresh);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task One_account_cannot_pass_its_open_request_limit_by_asking_for_many_titles_at_once()
    {
        await using var house = await Household.StartAsync($"{Database}_quota");

        // Ana's limit is two. Eight different titles in flight together.
        var attempts = await Task.WhenAll(Enumerable.Range(1, 8).Select(async i =>
        {
            using var response = await house.SendAsync(
                house.Ana, HttpMethod.Post, "/api/requests/", new { title = $"Title {i}", provider = "tmdb", externalId = $"{7000 + i}" });
            return response.StatusCode;
        }));

        Assert.Equal(2, attempts.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(6, attempts.Count(s => s == HttpStatusCode.BadRequest));

        using var mine = await house.GetAsync(house.Ana, "/api/requests/");
        using var list = await Household.JsonAsync(mine);
        Assert.Equal(2, list.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Asking_twice_for_the_same_title_is_harmless_and_two_decisions_at_once_have_one_winner()
    {
        await using var house = await Household.StartAsync($"{Database}_decisions");
        var body = new { title = "Heat", year = 1995, provider = "tmdb", externalId = "949" };

        using var first = await house.SendAsync(house.Ana, HttpMethod.Post, "/api/requests/", body);
        using var again = await house.SendAsync(house.Ana, HttpMethod.Post, "/api/requests/", body);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using var firstBody = await Household.JsonAsync(first);
        using var againBody = await Household.JsonAsync(again);
        Assert.False(firstBody.RootElement.GetProperty("alreadyRequested").GetBoolean());
        Assert.True(againBody.RootElement.GetProperty("alreadyRequested").GetBoolean());
        var id = firstBody.RootElement.GetProperty("requestId").GetString();
        Assert.Equal(id, againBody.RootElement.GetProperty("requestId").GetString());

        // An approval and a rejection together: one of them wins, the other is told what the request now is.
        var decisions = await Task.WhenAll(
            Decide(house, $"/api/requests/{id}/approve", new { }),
            Decide(house, $"/api/requests/{id}/reject", new { reason = "no" }));
        Assert.Single(decisions, d => d.Status == HttpStatusCode.NoContent);
        var loser = Assert.Single(decisions, d => d.Status != HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Conflict, loser.Status);
        Assert.Contains("requests.already_decided", loser.Body, StringComparison.Ordinal);

        await house.DrainAsync();
        using var mine = await house.GetAsync(house.Ana, "/api/requests/");
        using var list = await Household.JsonAsync(mine);
        var status = list.RootElement.EnumerateArray().Single().GetProperty("status").GetString();
        Assert.Contains(status, new[] { "Approved", "Rejected", "Available" });
    }

    private static async Task<(HttpStatusCode Status, string Body)> Decide(Household house, string uri, object body)
    {
        await Task.Yield();
        using var response = await house.SendAsync(house.Admin, HttpMethod.Post, uri, body);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Status, content type and body with the ids the probe mentioned replaced, so a hidden thing and a
    /// missing one compare equal exactly when nothing but the id they were asked by differs.
    /// </summary>
    private static async Task<string> Normalized(HttpResponseMessage response, params object[] ids)
    {
        var body = await response.Content.ReadAsStringAsync();
        foreach (var id in ids)
        {
            body = body.Replace(id.ToString()!, "<id>", StringComparison.OrdinalIgnoreCase);
        }

        return $"{(int)response.StatusCode}|{response.Content.Headers.ContentType?.MediaType}|{body}";
    }
}
