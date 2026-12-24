using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cinomni.Perf;

/// <summary>The device a viewer in the household has: it plays H.264 and AAC in MP4 and nothing else, so each fixture meets exactly one way of playing.</summary>
internal static class Device
{
    public static JsonNode Capability() => new JsonObject
    {
        ["containers"] = new JsonArray("mp4"),
        ["videoCodecs"] = new JsonArray("h264"),
        ["audioCodecs"] = new JsonArray("aac", "mp3"),
        ["maxHeight"] = 1080,
    };
}

/// <summary>A playback session as a player opens it, and the calls a player makes while it is open.</summary>
internal sealed class PlaybackSession(Api api, string sessionId, string method, string streamUrl, double requestMs)
{
    private readonly HashSet<string> _fetched = [];

    public string SessionId { get; } = sessionId;

    public string Method { get; } = method;

    public string StreamUrl { get; } = streamUrl;

    public double RequestMs { get; } = requestMs;

    public bool IsHls => Method != "DirectPlay";

    public static async Task<(PlaybackSession? Session, Reply Reply)> StartAsync(Api api, string assetId)
    {
        var body = new JsonObject { ["assetId"] = assetId, ["capability"] = Device.Capability() };
        var reply = await api.PostAsync("/api/playback/sessions", body);
        if (!reply.Ok || reply.Json() is not { } ticket)
        {
            return (null, reply);
        }

        return (
            new PlaybackSession(
                api, ticket["sessionId"]!.GetValue<string>(), ticket["method"]!.GetValue<string>(),
                ticket["streamUrl"]!.GetValue<string>(), reply.TotalMs),
            reply);
    }

    /// <summary>
    /// Waits for the first piece a player could show, as a player does: a range of the file for Direct Play, and for a
    /// stream the playlist (which answers "not yet" while FFmpeg works) and then its first segment. Returns the milliseconds.
    /// </summary>
    public async Task<(double Ms, string? Failure)> FirstMediaAsync(TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        if (!IsHls)
        {
            var range = await api.GetAsync(StreamUrl, range: "bytes=0-65535");
            return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, range.Status is 200 or 206 ? null : $"range answered {range.Status}");
        }

        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            var playlist = await api.GetAsync(StreamUrl);
            if (playlist.Status == 200)
            {
                var segment = SegmentsOf(playlist.Text()).FirstOrDefault();
                if (segment is not null)
                {
                    var file = await api.GetAsync(SegmentUrl(segment));
                    if (file.Status == 200)
                    {
                        _fetched.Add(segment);
                        return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, null);
                    }
                }
            }

            await Task.Delay(50);
        }

        return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, "no first segment in time");
    }

    private string SegmentUrl(string segment) => $"/api/playback/sessions/{SessionId}/hls/{segment}";

    /// <summary>What a player asks for in a pause of the stream: the next part of a file, or the playlist and the segments it has not got.</summary>
    public async Task<IReadOnlyList<Reply>> FetchMoreAsync(long offset)
    {
        if (!IsHls)
        {
            return [await api.GetAsync(StreamUrl, range: $"bytes={offset}-{offset + 262_143}")];
        }

        var replies = new List<Reply>();
        var playlist = await api.GetAsync(StreamUrl);
        replies.Add(playlist);
        if (playlist.Status != 200)
        {
            return replies;
        }

        foreach (var segment in SegmentsOf(playlist.Text()).Where(s => !_fetched.Contains(s)).Take(2))
        {
            replies.Add(await api.GetAsync(SegmentUrl(segment)));
            _fetched.Add(segment);
        }

        return replies;
    }

    public Task<Reply> ReportAsync(long positionTicks, long durationTicks, int sequence) => api.PostAsync(
        $"/api/playback/sessions/{SessionId}/progress",
        new JsonObject
        {
            ["positionTicks"] = positionTicks,
            ["durationTicks"] = durationTicks,
            ["isPaused"] = false,
            ["sequence"] = sequence,
        });

    public Task<Reply> StopAsync() => api.PostAsync($"/api/playback/sessions/{SessionId}/stop");

    private static IEnumerable<string> SegmentsOf(string playlist) => playlist
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => !line.StartsWith('#'))
        .Select(line => line.Split('?')[0]);
}
