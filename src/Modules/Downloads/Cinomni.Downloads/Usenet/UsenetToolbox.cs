using Microsoft.Extensions.Logging;

namespace Cinomni.Downloads.Usenet;

/// <summary>
/// The programs that verify, repair, list and unpack a Usenet release. An adapter, registered apart so
/// tests can replace it; the module decides what to do with what they report.
/// </summary>
public interface IUsenetTools
{
    /// <summary>
    /// Which of the programs this server has. A program found is remembered for the life of the process;
    /// one not found is asked about again after a while, so a slow first start is not taken for an
    /// absence for good.
    /// </summary>
    Task<UsenetToolAvailability> DetectAsync(CancellationToken cancellationToken);

    /// <summary><c>par2 verify</c> of the release in <paramref name="savePath"/>.</summary>
    Task<ToolRun> VerifyAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken);

    /// <summary><c>par2 repair</c> of the release in <paramref name="savePath"/>.</summary>
    Task<ToolRun> RepairAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken);

    /// <summary><c>lsar -ja</c>: what the archive holds, as JSON, without extracting anything.</summary>
    Task<ToolRun> ListAsync(string archive, CancellationToken cancellationToken);

    /// <summary>
    /// <c>unar</c> into <paramref name="outputDirectory"/>. <paramref name="overLimit"/> is asked every few
    /// seconds while it runs, and a true answer stops it.
    /// </summary>
    Task<ToolRun> ExtractAsync(string archive, string outputDirectory, long packedBytes, Func<bool> overLimit, CancellationToken cancellationToken);
}

/// <summary>
/// par2cmdline, lsar and unar run as child processes. Each run has a time limit that grows with the
/// size of the release but is never unbounded, and every path handed over is absolute, so no name a
/// poster chose can be read as an option.
/// </summary>
public sealed class UsenetToolbox(UsenetOptions options, ILogger<UsenetToolbox> logger, TimeProvider? clock = null) : IUsenetTools
{
    private const long GiB = 1L << 30;
    private static readonly TimeSpan DetectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long an answer that a program is missing stands before it is asked again.</summary>
    public static readonly TimeSpan RedetectAfter = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim detecting = new(1, 1);
    private UsenetToolAvailability? known;
    private DateTimeOffset knownAt;

    public async Task<UsenetToolAvailability> DetectAsync(CancellationToken cancellationToken)
    {
        if (Fresh() is { } answer)
        {
            return answer;
        }

        await detecting.WaitAsync(cancellationToken);
        try
        {
            if (Fresh() is { } settled)
            {
                return settled;
            }

            // A program once found stays found: only a missing one is asked about again.
            var previous = known ?? UsenetToolAvailability.None;
            var found = await DetectOnceAsync(options, logger, previous, first: known is null);
            known = found;
            knownAt = Now;
            return found;
        }
        finally
        {
            detecting.Release();
        }
    }

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private UsenetToolAvailability? Fresh() =>
        known is { } answer && (answer == UsenetToolAvailability.All || Now - knownAt < RedetectAfter)
            ? answer
            : null;

    public Task<ToolRun> VerifyAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken) =>
        ToolProcess.RunAsync(
            options.Par2Path,
            Par2Arguments("verify", savePath, mainPar2, files),
            savePath,
            Scaled(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), releaseBytes, TimeSpan.FromHours(4)),
            Par2Report.OutputLimit,
            cancellationToken);

    public Task<ToolRun> RepairAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken) =>
        ToolProcess.RunAsync(
            options.Par2Path,
            Par2Arguments("repair", savePath, mainPar2, files),
            savePath,
            Scaled(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(4), releaseBytes, TimeSpan.FromHours(12)),
            Par2Report.OutputLimit,
            cancellationToken);

    public Task<ToolRun> ListAsync(string archive, CancellationToken cancellationToken) =>
        ToolProcess.RunAsync(
            options.LsarPath,
            ["-ja", "-nr", archive],
            Path.GetDirectoryName(archive)!,
            ListTimeout,
            ArchiveListing.OutputLimit,
            cancellationToken);

    public Task<ToolRun> ExtractAsync(string archive, string outputDirectory, long packedBytes, Func<bool> overLimit, CancellationToken cancellationToken) =>
        ToolProcess.RunAsync(
            options.UnarPath,
            // -D: no folder of its own (the output folder is already this archive's); -nr: an archive inside
            // is left packed, never opened; -k skip: no resource-fork side files; -s: never overwrite, never ask.
            ["-q", "-D", "-nr", "-k", "skip", "-s", "-o", outputDirectory, archive],
            outputDirectory,
            Scaled(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2), packedBytes, TimeSpan.FromHours(8)),
            Par2Report.OutputLimit,
            cancellationToken,
            overLimit);

    /// <summary>A base allowance plus so much per gigabyte, capped. A run past it is killed.</summary>
    public static TimeSpan Scaled(TimeSpan baseline, TimeSpan perGiB, long bytes, TimeSpan cap)
    {
        var gib = Math.Max(0, bytes) / (double)GiB;
        var scaled = baseline + TimeSpan.FromTicks((long)Math.Min(perGiB.Ticks * gib, cap.Ticks));
        return scaled > cap ? cap : scaled;
    }

    private static List<string> Par2Arguments(string command, string savePath, string mainPar2, IReadOnlyList<string> files)
    {
        // -B: the folder the set's names are resolved in; --: everything after it is a file, whatever its name.
        var arguments = new List<string> { command, "-q", "-B" + Path.GetFullPath(savePath), "--", Path.GetFullPath(mainPar2) };
        arguments.AddRange(files.Select(Path.GetFullPath));
        return arguments;
    }

    private static async Task<UsenetToolAvailability> DetectOnceAsync(UsenetOptions options, ILogger logger, UsenetToolAvailability previous, bool first)
    {
        var tools = new UsenetToolAvailability(
            previous.Par2 || await AnswersAsync(options.Par2Path, "-V"),
            previous.Unar || await AnswersAsync(options.UnarPath, "-v"),
            previous.Lsar || await AnswersAsync(options.LsarPath, "-v"));
        // Said when the answer first comes or changes, not on every ask: a server without them would
        // otherwise repeat it every few minutes for as long as it runs.
        if (options.IsConfigured && (first || tools != previous) && (!tools.Par2 || !tools.CanUnpack))
        {
            logger.LogWarning(
                "Usenet: par2 {Par2}, unar {Unar}, lsar {Lsar}. Without par2 a release is not verified or repaired; "
                + "without unar and lsar a packed release is refused before it is fetched.",
                tools.Par2 ? "found" : "missing",
                tools.Unar ? "found" : "missing",
                tools.Lsar ? "found" : "missing");
        }

        return tools;
    }

    private static async Task<bool> AnswersAsync(string program, string versionFlag) =>
        (await ToolProcess.RunAsync(program, [versionFlag], Path.GetTempPath(), DetectTimeout, 4096, CancellationToken.None)).Succeeded;
}
