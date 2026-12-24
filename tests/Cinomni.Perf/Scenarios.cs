using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>One read the web client makes (or a page's reads together), named so a baseline and a later run line up scenario by scenario.</summary>
internal sealed record ReadScenario(string Group, string Name, string Actor, int Samples, Func<int, Task<Sample>> Call);

/// <summary>
/// The reads of the web client at L2, by page. A page that asks for several things asks together, and the scenario is
/// the time until the last answer is in. The inputs vary from one call to the next (another film, another word), so a
/// cache that answers the same question twice cannot flatter the number.
/// </summary>
internal static class Scenarios
{
    private static readonly string[] Words = ["amber", "harbour", "silent", "winter", "copper", "orchard", "lantern", "meridian"];

    public sealed record Inputs(IReadOnlyList<string> Films, IReadOnlyList<string> Series, IReadOnlyList<string> Targets);

    public static async Task<Inputs> DiscoverAsync(Api member, Api admin)
    {
        var films = await member.GetAsync("/api/catalog/works/page?kind=Movie&availability=Complete&limit=200");
        var series = await member.GetAsync("/api/catalog/works/page?kind=Series&limit=100");
        return new Inputs(
            Ids(films.Json()?["items"]), Ids(series.Json()?["items"]), []);
    }

    private static List<string> Ids(JsonNode? items) =>
        items is JsonArray array ? array.Select(i => i!["id"]!.GetValue<string>()).ToList() : [];

    public static List<ReadScenario> Build(Api member, Api ceiling, Api admin, Inputs inputs)
    {
        string Film(int i) => inputs.Films[Math.Abs(i * 7 + 3) % inputs.Films.Count];
        string Show(int i) => inputs.Series[Math.Abs(i * 5 + 1) % inputs.Series.Count];
        string Word(int i) => Words[Math.Abs(i) % Words.Length];

        var works = Measurer.Get(member, _ => "/api/catalog/works");
        var scenarios = new List<ReadScenario>
        {
            // What any request costs before it does its own work: the session is found and the account read.
            new("floor", "identity.me", "member", 30, Measurer.Get(member, _ => "/api/identity/me")),

            // Home: the four reads its first paint waits for (works, every asset, continue watching, the calendar).
            new("home", "catalog.works.all", "member", 30, works),
            new("home", "catalog.works.all", "ceiling", 30, Measurer.Get(ceiling, _ => "/api/catalog/works")),
            new("home", "catalog.works.all", "admin", 30, Measurer.Get(admin, _ => "/api/catalog/works")),
            new("home", "library.assets.all", "member", 30, Measurer.Get(member, _ => "/api/library/assets")),
            new("home", "playback.continue", "member", 30, Measurer.Get(member, _ => "/api/playback/continue?limit=24")),
            new("home", "monitoring.calendar", "member", 30, Measurer.Get(member, _ => "/api/monitoring/calendar")),
            new("home", "home.first-paint", "member", 30, Measurer.Together(member, _ =>
                ["/api/catalog/works", "/api/library/assets", "/api/playback/continue?limit=24", "/api/monitoring/calendar"])),
            new("home", "home.first-paint", "admin", 30, Measurer.Together(admin, _ =>
                ["/api/catalog/works", "/api/library/assets", "/api/playback/continue?limit=24", "/api/monitoring/calendar", "/api/catalog/import-list"])),

            // Library: a page at a time, the way the library view walks it.
            new("library", "catalog.page.first", "member", 30, Measurer.Get(member, _ => "/api/catalog/works/page?offset=0&limit=100")),
            new("library", "catalog.page.deep", "member", 30, Measurer.Get(member, _ => "/api/catalog/works/page?offset=900&limit=100")),
            new("library", "catalog.page.by-year", "member", 30, Measurer.Get(member, _ => "/api/catalog/works/page?offset=0&limit=100&sort=Year")),
            new("library", "catalog.page.filtered", "member", 30, Measurer.Get(member, i => $"/api/catalog/works/page?kind=Movie&genre={(i % 2 == 0 ? "Drama" : "Comedy")}&availability=Complete&sort=Added&limit=100")),
            new("library", "catalog.page.search", "member", 30, Measurer.Get(member, i => $"/api/catalog/works/page?q={Word(i)}&limit=100")),
            new("library", "catalog.facets", "member", 30, Measurer.Get(member, _ => "/api/catalog/works/facets")),
            new("library", "catalog.collections", "member", 30, Measurer.Get(member, _ => "/api/catalog/collections")),

            // Search as typed: the web client reads the whole list once and filters it in the browser (that read is
            // catalog.works.all); these are the same keystrokes asked of the server's own bounded page.
            new("search", "catalog.search.keystroke", "member", 40, Measurer.Get(member, i =>
            {
                var word = Word(Math.Abs(i) / 6);
                return $"/api/catalog/works/page?q={word[..Math.Min(word.Length, 1 + Math.Abs(i) % 6)]}&limit=8";
            })),

            // Titles.
            new("work", "film.page", "member", 30, async i =>
            {
                var id = Film(i);
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var first = await Task.WhenAll(
                    member.GetAsync($"/api/catalog/works/{id}"),
                    member.GetAsync($"/api/library/assets/?workId={id}"),
                    member.GetAsync($"/api/monitoring/works/{id}/target"));
                var asset = first[1].Json() is JsonArray { Count: > 0 } list ? list[0]!["id"]?.GetValue<string>() : null;
                var resume = asset is null ? null : await member.GetAsync($"/api/playback/progress/{asset}");
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var all = first.Concat(resume is null ? [] : [resume]).ToList();
                return new Sample(elapsed, all.Max(r => r.HeadersMs), all.Sum(r => r.Bytes), all.FirstOrDefault(r => r.Status >= 500)?.Status ?? 200);
            }),
            new("work", "series.page", "member", 30, async i =>
            {
                var id = Show(i);
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var first = await Task.WhenAll(
                    member.GetAsync($"/api/catalog/works/{id}"),
                    member.GetAsync($"/api/catalog/works/{id}/seasons"),
                    member.GetAsync($"/api/catalog/works/{id}/seasons/1/episodes"),
                    member.GetAsync($"/api/monitoring/works/{id}/targets"),
                    member.GetAsync($"/api/library/assets/?workId={id}"));
                var second = await Task.WhenAll(
                    member.GetAsync($"/api/playback/watch-states?workIds={id}"),
                    member.GetAsync($"/api/playback/next-up/{id}"));
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var all = first.Concat(second).ToList();
                return new Sample(elapsed, all.Max(r => r.HeadersMs), all.Sum(r => r.Bytes), all.FirstOrDefault(r => r.Status >= 500)?.Status ?? 200);
            }),

            // Calendar, activity, bell: each page asks for the whole list of works as well.
            new("calendar", "calendar.page", "member", 30, Measurer.Together(member, _ => ["/api/monitoring/calendar", "/api/catalog/works"])),
            new("activity", "monitoring.targets.all", "admin", 30, Measurer.Get(admin, _ => "/api/monitoring/targets")),
            new("activity", "activity.page", "admin", 30, Measurer.Together(admin, _ =>
            [
                "/api/acquisition/intents", "/api/catalog/works", "/api/monitoring/targets", "/api/downloads/", "/api/downloads/tunnel", "/api/downloads/waiting",
            ])),
            new("bell", "notifications.unread-count", "member", 30, Measurer.Get(member, _ => "/api/notifications/unread-count")),
            new("bell", "notifications.open", "member", 30, Measurer.Together(member, _ =>
                ["/api/notifications/?unreadOnly=false&limit=50", "/api/catalog/works"])),
            new("bell", "requests.pending-count", "admin", 30, Measurer.Get(admin, _ => "/api/requests/pending-count")),

            // Viewing state.
            new("viewing", "playback.in-progress", "member", 30, Measurer.Get(member, _ => "/api/playback/in-progress?limit=24")),
            new("viewing", "playback.next-up", "member", 30, Measurer.Get(member, i => $"/api/playback/next-up/{Show(i)}")),
            new("viewing", "playback.history", "member", 30, Measurer.Get(member, _ => "/api/playback/history?limit=30")),
            new("viewing", "playback.watch-states.page", "member", 30, Measurer.Get(member, i =>
                "/api/playback/watch-states?" + string.Join('&', Enumerable.Range(0, 24).Select(k => "workIds=" + Film(i + k))))),

            // Administration.
            new("admin", "operations.attention", "admin", 30, Measurer.Get(admin, _ => "/api/operations/attention")),
            new("admin", "operations.queue", "admin", 30, Measurer.Get(admin, _ => "/api/operations/queue")),
            new("admin", "operations.jobs", "admin", 30, Measurer.Get(admin, _ => "/api/operations/jobs")),
            new("admin", "operations.diagnostics", "admin", 20, Measurer.Get(admin, _ => "/api/operations/diagnostics")),
            new("admin", "operations.audit", "admin", 30, Measurer.Get(admin, _ => "/api/operations/audit?limit=50")),
            new("admin", "operations.storage", "admin", 30, Measurer.Get(admin, _ => "/api/operations/storage")),
            new("admin", "operations.settings", "admin", 30, Measurer.Get(admin, _ => "/api/operations/settings")),
            new("admin", "operations.failed-commands", "admin", 30, Measurer.Get(admin, _ => "/api/operations/commands/failed?limit=50")),
            new("admin", "imports.list", "admin", 30, Measurer.Get(admin, _ => "/api/imports/")),
            new("admin", "requests.list", "admin", 30, Measurer.Get(admin, _ => "/api/requests/")),
            new("admin", "identity.users", "admin", 30, Measurer.Get(admin, _ => "/api/identity/users")),
            new("admin", "discovery.indexers", "admin", 30, Measurer.Get(admin, _ => "/api/discovery/indexers")),
            new("admin", "catalog.import-list", "admin", 30, Measurer.Get(admin, _ => "/api/catalog/import-list")),
        };
        return scenarios;
    }
}
