using Cinomni.Downloads.Usenet;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// par2, lsar and unar as a test scripts them: each answers what the test says, in the order it is
/// asked, and every call is recorded. What the module does with the answers is what is under test.
/// </summary>
internal sealed class FakeUsenetTools : IUsenetTools
{
    public UsenetToolAvailability Available { get; set; } = UsenetToolAvailability.All;

    public Queue<Func<string, ToolRun>> Verifications { get; } = new();

    public Queue<Func<string, ToolRun>> Repairs { get; } = new();

    public Func<string, ToolRun> List { get; set; } = _ => throw new InvalidOperationException("No listing was scripted.");

    public Queue<Func<string, string, Func<bool>, ToolRun>> Extractions { get; } = new();

    public List<string> Calls { get; } = [];

    /// <summary>
    /// When set, the next repair or extraction does not answer: it says it has started and runs until
    /// its token is cancelled, as a real program would until its tree is killed.
    /// </summary>
    public bool RunUntilStopped { get; set; }

    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The folder the last repair was run in, and what was in it while it ran.</summary>
    public string? RepairedIn { get; private set; }

    public string[] RepairFolderHeld { get; private set; } = [];

    public Task<UsenetToolAvailability> DetectAsync(CancellationToken cancellationToken) => Task.FromResult(Available);

    public Task<ToolRun> VerifyAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken)
    {
        Calls.Add("verify");
        return Task.FromResult(Verifications.Dequeue()(savePath));
    }

    public async Task<ToolRun> RepairAsync(string savePath, string mainPar2, IReadOnlyList<string> files, long releaseBytes, CancellationToken cancellationToken)
    {
        Calls.Add("repair");
        RepairedIn = savePath;
        RepairFolderHeld = [.. Directory.GetFileSystemEntries(savePath).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal)];
        await StopHereAsync(cancellationToken);
        return Repairs.Dequeue()(savePath);
    }

    public Task<ToolRun> ListAsync(string archive, CancellationToken cancellationToken)
    {
        Calls.Add("list " + Path.GetFileName(archive));
        return Task.FromResult(List(archive));
    }

    public async Task<ToolRun> ExtractAsync(string archive, string outputDirectory, long packedBytes, Func<bool> overLimit, CancellationToken cancellationToken)
    {
        Calls.Add("extract " + Path.GetFileName(archive));
        await StopHereAsync(cancellationToken);
        return Extractions.Dequeue()(archive, outputDirectory, overLimit);
    }

    private async Task StopHereAsync(CancellationToken cancellationToken)
    {
        if (!RunUntilStopped)
        {
            return;
        }

        RunUntilStopped = false;
        Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public static ToolRun Ran(int exitCode, string output = "") => new(true, false, false, exitCode, output, false, string.Empty);

    /// <summary>What par2 says when every block is there.</summary>
    public static ToolRun Intact() => Ran(0, "Loading \"Film.par2\".\nTarget: \"Film.part1.rar\" - found.\n\nAll files are correct, repair is not required.\n");

    /// <summary>What par2 says when blocks are missing and no recovery data is on disk to rebuild them.</summary>
    public static ToolRun NeedsBlocks(int blocks) => Ran(
        2,
        "Loading \"Film.par2\".\nTarget: \"Film.part1.rar\" - damaged. Found 12 of 16 data blocks.\n\n"
        + $"Repair is required.\nRepair is not possible.\nYou need {blocks} more recovery blocks to be able to repair.\n");

    public static ToolRun Repairable() => Ran(
        1,
        "Loading \"Film.par2\".\nTarget: \"Film.part1.rar\" - damaged. Found 12 of 16 data blocks.\n\nRepair is required.\nRepair is possible.\n");

    public static ToolRun Repaired() => Ran(
        0,
        "Target: \"Film.part1.rar\" - damaged. Found 12 of 16 data blocks.\n\nRepair is required.\nRepair is possible.\n\n"
        + "Verifying repaired files:\n\nTarget: \"Film.part1.rar\" - found.\n\nRepair complete.\n");

    /// <summary>lsar's listing of an archive holding the named files, each of the given size.</summary>
    public static ToolRun Listing(params (string Name, long Size)[] entries)
    {
        var contents = string.Join(",", entries.Select((entry, index) =>
            $"{{\"XADFileName\":\"{entry.Name}\",\"XADFileSize\":{entry.Size},\"XADCompressedSize\":{entry.Size},\"XADIndex\":{index}}}"));
        return Ran(0, $"{{\"lsarFormatVersion\":2,\"lsarContents\":[{contents}],\"lsarFormatName\":\"RAR 5\",\"lsarProperties\":{{}}}}");
    }

    /// <summary>An extraction that writes <paramref name="name"/> with <paramref name="content"/>, as unar would.</summary>
    public static Func<string, string, Func<bool>, ToolRun> Writes(string name, byte[] content) => (_, output, _) =>
    {
        var path = Path.Combine(output, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return Ran(0);
    };
}
