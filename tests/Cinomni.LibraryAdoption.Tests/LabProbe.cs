using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Cinomni.Import.Contracts;
using Cinomni.Import.Probe;

namespace Cinomni.LibraryAdoption.Tests;

/// <summary>
/// Reads the made-up videos of these tests, whose text says how long they last and what is in them, and
/// writes down every path it was asked to read: a scan that finds nothing new must not ask at all.
/// </summary>
internal sealed class LabProbe : IMediaProbe
{
    private static readonly Regex Header = new(@"^video seconds=(\d+) height=(\d+)", RegexOptions.CultureInvariant);

    private readonly ConcurrentQueue<string> _asked = new();
    private int _running;
    private int _most;

    /// <summary>Set to make the analyser itself fail, as when ffprobe is not installed.</summary>
    public MediaProbeOutcome? Fails { get; set; }

    /// <summary>Part of a path: with it, <see cref="Fails"/> holds only for the files it is in.</summary>
    public string FailsOn { get; set; } = string.Empty;

    /// <summary>Called with the path before each answer; a test interrupts a scan from here.</summary>
    public Action<string>? OnProbe { get; set; }

    public IReadOnlyList<string> Asked => [.. _asked];

    public int MostAtOnce => _most;

    public void Forget() => _asked.Clear();

    public async Task<MediaInfo> ProbeAsync(string filePath, CancellationToken cancellationToken = default) =>
        (await InspectAsync(filePath, cancellationToken)).Info;

    public async Task<MediaProbeResult> InspectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        _asked.Enqueue(filePath);
        var running = Interlocked.Increment(ref _running);
        InterlockedMax(ref _most, running);
        try
        {
            OnProbe?.Invoke(filePath);
            cancellationToken.ThrowIfCancellationRequested();
            if (Fails is { } outcome && filePath.Contains(FailsOn, StringComparison.Ordinal))
            {
                return new MediaProbeResult(outcome, MediaInfo.Empty);
            }

            using var reader = File.OpenText(filePath);
            var header = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
            if (header == "audio only")
            {
                return new MediaProbeResult(MediaProbeOutcome.Read, new MediaInfo("matroska,webm", 60, 1, [Audio(0)]));
            }

            var match = Header.Match(header);
            return match.Success
                ? new MediaProbeResult(MediaProbeOutcome.Read, Video(Number(match, 1), Number(match, 2)))
                : new MediaProbeResult(MediaProbeOutcome.Unreadable, MediaInfo.Empty);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private static MediaInfo Video(int seconds, int height) => new(
        "matroska,webm",
        seconds,
        4_000_000,
        [
            new MediaStreamInfo(0, MediaStreamKind.Video, "h264", null, height * 16 / 9, height, null, true, false, "Sdr"),
            Audio(1),
        ]);

    private static MediaStreamInfo Audio(int index) => new(index, MediaStreamKind.Audio, "aac", "eng", null, null, 2, true, false);

    private static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
