using System.Diagnostics;
using Cinomni.Import.Probe;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Import.Tests;

/// <summary>
/// What the real adapter makes of the ways an analysis can end. Which of them are about the file decides
/// whether a release is blamed or the import waits.
/// </summary>
public sealed class FfprobeOutcomeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cinomni-ffprobe-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [ShellScriptTheory]
    [InlineData("exit 1", "Unreadable")]
    [InlineData("echo 'not json'", "Unreadable")]
    [InlineData("echo '{}'", "Read")]
    [InlineData("exit 126", "Unavailable")]
    [InlineData("exit 127", "Unavailable")]
    [InlineData("exit 137", "Unavailable")]
    public async Task How_the_analyser_ends_says_whether_the_file_is_to_blame(string script, string outcome)
    {
        var probe = new FfprobeMediaProbe(new FfprobeOptions { BinaryPath = Script(script) }, NullLogger<FfprobeMediaProbe>.Instance);

        Assert.Equal(outcome, (await probe.InspectAsync("/data/film.mkv")).Outcome.ToString());
    }

    [ShellScriptTheory]
    [InlineData("exec sleep 30")]
    public async Task An_analysis_that_does_not_end_is_stopped_and_blames_nobody(string script)
    {
        var probe = new FfprobeMediaProbe(
            new FfprobeOptions { BinaryPath = Script(script), Timeout = TimeSpan.FromMilliseconds(300) },
            NullLogger<FfprobeMediaProbe>.Instance);
        var watch = Stopwatch.StartNew();

        var result = await probe.InspectAsync("/data/film.mkv");

        Assert.Equal(MediaProbeOutcome.TimedOut, result.Outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task An_analyser_that_is_not_installed_blames_nobody()
    {
        var probe = new FfprobeMediaProbe(
            new FfprobeOptions { BinaryPath = Path.Combine(_folder, "not-there") }, NullLogger<FfprobeMediaProbe>.Instance);

        Assert.Equal(MediaProbeOutcome.Unavailable, (await probe.InspectAsync("/data/film.mkv")).Outcome);
    }

    private string Script(string body)
    {
        var path = Path.Combine(_folder, "ffprobe");
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }
}
