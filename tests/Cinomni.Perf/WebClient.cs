using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>
/// What the web client asks the server for when it opens a page, request by request: what it asks for together goes out
/// together, and what it can only ask once it has an answer comes after that answer. Two versions of it are kept under
/// the same names. <c>previous</c> is the client up to 0.1.0-alpha.5, which read the whole catalogue on five pages and
/// every library file on Home; <c>current</c> is this checkout's. A build can only answer the client that was made for
/// it, so a comparison runs each build with its own.
/// </summary>
internal abstract class WebClient
{
    /// <summary>How many ids the web client puts in one request.</summary>
    private const int IdsPerRequest = 60;

    public static WebClient From(Options options) => options.Get("client", "current") switch
    {
        "current" => new Current(),
        "previous" => new Previous(),
        var other => throw new ArgumentException($"--client takes 'current' or 'previous', not '{other}'."),
    };

    public abstract string Name { get; }

    /// <summary>Home as a member or an administrator sees it, until every row and the featured title are complete.</summary>
    public abstract Task<Sample> HomeAsync(Api api, bool administrator);

    /// <summary>The search field as it opens, before anything is typed.</summary>
    public abstract Task<Sample> SearchOpenAsync(Api api);

    /// <summary>One pause in the typing. The previous client asked nothing: it had the whole catalogue already.</summary>
    public abstract Task<Sample> SearchTypedAsync(Api api, string term);

    public abstract Task<Sample> CalendarAsync(Api api);

    public abstract Task<Sample> ActivityAsync(Api api);

    /// <summary>The list under the bell, opened.</summary>
    public abstract Task<Sample> NotificationsAsync(Api api);

    /// <summary>The pages as scenarios, each of which can be asked of one signed-in account.</summary>
    public IReadOnlyList<(string Name, string Actor, Func<int, Task<Sample>> Call)> Pages(Api member, Api admin) =>
    [
        ("home", "member", _ => HomeAsync(member, administrator: false)),
        ("home", "admin", _ => HomeAsync(admin, administrator: true)),
        ("search.open", "member", _ => SearchOpenAsync(member)),
        ("search.typed", "member", index => SearchTypedAsync(member, Term(index))),
        ("calendar", "member", _ => CalendarAsync(member)),
        ("activity", "admin", _ => ActivityAsync(admin)),
        ("notifications", "member", _ => NotificationsAsync(member)),
    ];

    /// <summary>What has been typed at the pause: from two letters of a word to all of it, another word every five pauses.</summary>
    private static string Term(int index)
    {
        var word = Scenarios.Words[Math.Abs(index) / 5 % Scenarios.Words.Length];
        return word[..Math.Min(word.Length, 2 + Math.Abs(index) % 5)];
    }

    /// <summary>The requests of one page as they are made and answered.</summary>
    private sealed class Visit(Api api)
    {
        private readonly long _start = Stopwatch.GetTimestamp();

        private readonly List<Reply> _replies = [];

        public async Task<Reply[]> AskAsync(params IEnumerable<string> paths)
        {
            var replies = await Task.WhenAll(paths.Select(path => api.GetAsync(path)));
            _replies.AddRange(replies);
            return replies;
        }

        public Sample Done() => new(
            Stopwatch.GetElapsedTime(_start).TotalMilliseconds,
            _replies.Count == 0 ? 0 : _replies.Max(reply => reply.HeadersMs),
            _replies.Sum(reply => reply.Bytes),
            _replies.FirstOrDefault(reply => !reply.Ok)?.Status ?? 200);
    }

    private static IEnumerable<JsonNode> Rows(JsonNode? list) => (list as JsonArray ?? []).OfType<JsonNode>();

    private static string? Text(JsonNode row, string name) => row[name]?.GetValue<string>();

    private static IEnumerable<string> ById(string route, IEnumerable<string?> ids) =>
        ids.OfType<string>().Distinct().Order(StringComparer.Ordinal).Chunk(IdsPerRequest)
            .Select(chunk => $"{route}?{string.Join('&', chunk.Select(id => "ids=" + id))}");

    private sealed class Previous : WebClient
    {
        public override string Name => "previous";

        public override async Task<Sample> HomeAsync(Api api, bool administrator)
        {
            var visit = new Visit(api);
            var first = await visit.AskAsync(
            [
                "/api/catalog/works", "/api/library/assets", "/api/playback/continue?limit=24", "/api/monitoring/calendar",
                .. administrator ? ["/api/catalog/import-list"] : Array.Empty<string>(),
            ]);

            // The newest title that can be watched and has a backdrop: every seeded title has one.
            var featured = Rows(first[0].Json())
                .Where(work => work["hasAsset"]!.GetValue<bool>())
                .MaxBy(work => Text(work, "id"), StringComparer.Ordinal);
            if (featured is not null)
            {
                var id = Text(featured, "id");
                await visit.AskAsync(
                [
                    $"/api/catalog/works/{id}",
                    .. Text(featured, "kind") == "Series" ? [$"/api/playback/next-up/{id}"] : Array.Empty<string>(),
                ]);
            }

            return visit.Done();
        }

        public override Task<Sample> SearchOpenAsync(Api api) => OnceAsync(api, "/api/catalog/works");

        public override Task<Sample> SearchTypedAsync(Api api, string term) => Task.FromResult(new Sample(0, 0, 0, 200));

        public override Task<Sample> CalendarAsync(Api api) => OnceAsync(api, "/api/monitoring/calendar", "/api/catalog/works");

        public override Task<Sample> ActivityAsync(Api api) => OnceAsync(
            api, "/api/acquisition/intents", "/api/catalog/works", "/api/monitoring/targets",
            "/api/downloads/", "/api/downloads/tunnel", "/api/downloads/waiting");

        public override Task<Sample> NotificationsAsync(Api api) =>
            OnceAsync(api, "/api/notifications/?unreadOnly=false&limit=50", "/api/catalog/works");
    }

    private sealed class Current : WebClient
    {
        public override string Name => "current";

        public override async Task<Sample> HomeAsync(Api api, bool administrator)
        {
            var visit = new Visit(api);
            var first = await visit.AskAsync(
            [
                "/api/catalog/works/recent?limit=20", "/api/playback/continue?limit=24", "/api/monitoring/calendar?limit=12",
                .. administrator ? ["/api/catalog/import-list"] : Array.Empty<string>(),
            ]);

            var second = new List<string>();
            if (first[0].Json()?["featured"] is { } featured)
            {
                var id = Text(featured, "id");
                second.Add($"/api/catalog/works/{id}");
                second.Add(Text(featured, "kind") == "Series" ? $"/api/playback/next-up/{id}" : $"/api/library/assets/?workId={id}");
            }

            if (administrator)
            {
                second.AddRange(ById("/api/catalog/works/by-ids", Rows(first[3].Json()?["entries"]).Select(entry => Text(entry, "workId"))));
            }

            await visit.AskAsync(second);
            return visit.Done();
        }

        public override Task<Sample> SearchOpenAsync(Api api) => OnceAsync(api, "/api/catalog/works/recent?limit=20");

        public override Task<Sample> SearchTypedAsync(Api api, string term) =>
            OnceAsync(api, $"/api/catalog/works/page?offset=0&limit=8&q={Uri.EscapeDataString(term)}&sort=Relevance");

        public override Task<Sample> CalendarAsync(Api api) => OnceAsync(api, "/api/monitoring/calendar");

        public override async Task<Sample> ActivityAsync(Api api)
        {
            var visit = new Visit(api);
            var first = await visit.AskAsync(
                GoalPage("Exhausted"),
                GoalPage("Requested", "Planned", "Searching", "CandidateSelected", "Downloading", "Importing"),
                GoalPage("Available", "Cancelled"),
                "/api/downloads/", "/api/downloads/tunnel", "/api/downloads/waiting");
            var listed = first.Take(3).SelectMany(page => Rows(page.Json()?["items"])).ToList();
            await visit.AskAsync(
                ById("/api/catalog/works/by-ids", listed.Select(goal => Text(goal, "workId")))
                    .Concat(ById("/api/monitoring/targets/by-ids", listed.Select(goal => Text(goal, "targetId")))));
            return visit.Done();
        }

        public override Task<Sample> NotificationsAsync(Api api) =>
            OnceAsync(api, "/api/notifications/?unreadOnly=false&limit=50");

        private static string GoalPage(params string[] states) =>
            $"/api/acquisition/intents/page?offset=0&limit=50&{string.Join('&', states.Select(state => "state=" + state))}";
    }

    private static async Task<Sample> OnceAsync(Api api, params string[] paths)
    {
        var visit = new Visit(api);
        await visit.AskAsync(paths);
        return visit.Done();
    }
}
