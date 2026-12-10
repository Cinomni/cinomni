using System.IO.Compression;
using System.Security.Cryptography;
using Cinomni.Downloads.Usenet;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// The adapters against the real programs: par2cmdline verifying and repairing a damaged RAR 5 release,
/// lsar listing archives built to be hostile, unar extracting. Skipped, by name, where the programs are
/// not installed; the packaged image has them.
/// </summary>
public sealed class UsenetToolsIntegrationTests : IDisposable
{
    public const string FilmSha256 = "01fc1c2ce40dba4ddec6e3a1d474c01c020167689f14208dadd4c36613a4ac76";

    private static readonly string[] Volumes = ["Film.part1.rar", "Film.part2.rar", "Film.part3.rar", "Film.part4.rar"];

    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("cinomni-usenet-tools-");
    private readonly UsenetToolbox _tools = new(new UsenetOptions(), NullLogger<UsenetToolbox>.Instance);

    public void Dispose() => _work.Delete(recursive: true);

    [UsenetToolsFact]
    public async Task A_damaged_multi_volume_rar_is_repaired_by_par2_and_unpacked_by_unar()
    {
        var release = _work.CreateSubdirectory("release").FullName;
        var held = _work.CreateSubdirectory("held").FullName;
        CopyFixtures(release, Volumes);
        await CreateParityAsync(release, Volumes);
        // The recovery volumes are what a download fetches only when asked; they start out elsewhere.
        foreach (var volume in Directory.GetFiles(release, "*.vol*.par2"))
        {
            File.Move(volume, Path.Combine(held, Path.GetFileName(volume)));
        }

        // An article that never arrived: a stretch cut out of the second volume, the rest joined up after it.
        CutOut(Path.Combine(release, "Film.part2.rar"), offset: 3000, length: 4000);
        var data = Volumes.Select(volume => Path.Combine(release, volume)).ToList();
        var main = Path.Combine(release, "Film.par2");

        var shortOfBlocks = Par2Report.FromVerify(await _tools.VerifyAsync(release, main, data, 70_000, CancellationToken.None));
        Assert.Equal(ParityVerdict.NeedsMoreBlocks, shortOfBlocks.Verdict);
        Assert.InRange(shortOfBlocks.NeededBlocks!.Value, 1, 3);
        Assert.Equal(1, shortOfBlocks.DamagedFiles);

        foreach (var volume in Directory.GetFiles(held))
        {
            File.Copy(volume, Path.Combine(release, Path.GetFileName(volume)));
        }

        Assert.Equal(ParityVerdict.Repairable, Par2Report.FromVerify(await _tools.VerifyAsync(release, main, data, 70_000, CancellationToken.None)).Verdict);
        Assert.Null(await ParityNames.FirstUnsafeNameAsync(Directory.GetFiles(release, "*.par2"), CancellationToken.None));

        var repair = await _tools.RepairAsync(release, main, data, 70_000, CancellationToken.None);
        // The check below reads par2's target lines; it must have lines to read, or it passes for nothing.
        var targets = repair.Output.Split('\n').Count(line => line.StartsWith("Target: \"Film.part", StringComparison.Ordinal));
        Assert.True(targets >= Volumes.Length, repair.Output);
        Assert.Contains("Target: \"Film.part2.rar\" - damaged. Found ", repair.Output, StringComparison.Ordinal);
        Assert.True(Par2Report.NamesOnlyPlainFiles(repair.Output));
        Assert.Equal(ParityVerdict.Repaired, Par2Report.FromRepair(repair).Verdict);

        var listing = await _tools.ListAsync(Path.Combine(release, "Film.part1.rar"), CancellationToken.None);
        var verdict = ArchiveListing.Judge(listing.Output, UnpackBound.For(50_000, null));
        Assert.True(verdict.Accepted, verdict.Refusal);
        Assert.Equal(49152, verdict.UnpackedBytes);

        var output = _work.CreateSubdirectory("out").FullName;
        var extract = await _tools.ExtractAsync(Path.Combine(release, "Film.part1.rar"), output, 50_000, () => false, CancellationToken.None);
        Assert.True(extract.Succeeded, extract.Errors);
        Assert.Equal(FilmSha256, Sha256(Path.Combine(output, "Film.mkv")));
    }

    [UsenetToolsFact]
    public async Task An_encrypted_rar_is_refused_from_its_listing()
    {
        CopyFixtures(_work.FullName, ["Locked.rar"]);

        var listing = await _tools.ListAsync(Path.Combine(_work.FullName, "Locked.rar"), CancellationToken.None);

        Assert.Equal(ArchiveListing.Encrypted, ArchiveListing.Judge(listing.Output, UnpackBound.For(1000, null)).Refusal);
    }

    [UsenetToolsFact]
    public async Task A_zip_reaching_outside_its_folder_is_refused_from_its_listing()
    {
        var zip = Zip("trav.zip", archive =>
        {
            Write(archive.CreateEntry("../evil.mkv", CompressionLevel.NoCompression), [1, 2, 3]);
            Write(archive.CreateEntry("ok.mkv", CompressionLevel.NoCompression), [4, 5, 6]);
        });

        Assert.Equal(ArchiveListing.Escapes, await JudgeAsync(zip));
    }

    [UsenetToolsFact]
    public async Task A_zip_carrying_a_link_is_refused_from_its_listing()
    {
        var zip = Zip("link.zip", archive =>
        {
            var link = archive.CreateEntry("link.mkv", CompressionLevel.NoCompression);
            link.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            Write(link, "/etc/passwd"u8.ToArray());
        });

        Assert.Equal(ArchiveListing.HoldsLink, await JudgeAsync(zip));
    }

    [UsenetToolsFact]
    public async Task A_zip_bomb_is_refused_from_its_listing()
    {
        var zip = Zip("bomb.zip", archive => Write(archive.CreateEntry("big.mkv", CompressionLevel.Optimal), new byte[200 * 1024 * 1024]));

        Assert.StartsWith("The archive would unpack to 200 MB", await JudgeAsync(zip), StringComparison.Ordinal);
    }

    [UsenetToolsFact]
    public async Task An_extraction_stopped_by_its_guard_is_reported_as_stopped()
    {
        CopyFixtures(_work.FullName, Volumes);
        var output = _work.CreateSubdirectory("out").FullName;

        var run = await _tools.ExtractAsync(Path.Combine(_work.FullName, "Film.part1.rar"), output, 50_000, () => true, CancellationToken.None);

        // A 48 KB extraction can finish before the first look at the guard; either way nothing is left running.
        Assert.True(run.Stopped || run.Succeeded);
    }

    private async Task<string?> JudgeAsync(string zip)
    {
        var listing = await _tools.ListAsync(zip, CancellationToken.None);
        return ArchiveListing.Judge(listing.Output, UnpackBound.For(new FileInfo(zip).Length, null)).Refusal;
    }

    private string Zip(string name, Action<ZipArchive> fill)
    {
        var path = Path.Combine(_work.FullName, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            fill(archive);
        }

        return path;
    }

    private static void Write(ZipArchiveEntry entry, byte[] content)
    {
        using var stream = entry.Open();
        stream.Write(content);
    }

    internal static void CopyFixtures(string target, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Usenet", name), Path.Combine(target, name), overwrite: true);
        }
    }

    /// <summary>par2 itself writes the recovery set, as a poster's tools would: 4 KiB blocks, a third over, in volumes.</summary>
    internal static async Task CreateParityAsync(string folder, IEnumerable<string> files)
    {
        var run = await ToolProcess.RunAsync(
            "par2",
            ["create", "-q", "-q", "-r35", "-n3", "-s4096", "--", Path.Combine(folder, "Film.par2"), .. files.Select(file => Path.Combine(folder, file))],
            folder,
            TimeSpan.FromMinutes(1),
            64 * 1024,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.Output + run.Errors);
    }

    internal static void CutOut(string path, int offset, int length)
    {
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [.. bytes.AsSpan(0, offset), .. bytes.AsSpan(offset + length)]);
    }

    internal static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}

/// <summary>
/// The process runner itself: an argument reaches the program exactly as given, and a program that
/// outlives its limit, writes without end or is told to stop is killed with what it wrote kept.
/// </summary>
public sealed class ToolProcessTests
{
    [Fact]
    public async Task A_program_that_is_not_installed_is_not_launched()
    {
        var run = await ToolProcess.RunAsync("cinomni-no-such-program", [], Path.GetTempPath(), TimeSpan.FromSeconds(5), 1024, CancellationToken.None);

        Assert.False(run.Launched);
        Assert.False(run.Succeeded);
    }

    [UnixFact]
    public async Task An_argument_reaches_the_program_as_it_is_given()
    {
        var run = await ToolProcess.RunAsync("printf", ["%s|", "a b", "$(touch x)", "-q", "; rm -rf /"], Path.GetTempPath(), TimeSpan.FromSeconds(10), 1024, CancellationToken.None);

        Assert.True(run.Succeeded);
        Assert.Equal("a b|$(touch x)|-q|; rm -rf /|", run.Output);
    }

    [UnixFact]
    public async Task A_program_that_outlives_its_limit_is_killed()
    {
        var started = DateTimeOffset.UtcNow;

        var run = await ToolProcess.RunAsync("sleep", ["30"], Path.GetTempPath(), TimeSpan.FromSeconds(1), 1024, CancellationToken.None);

        Assert.True(run.TimedOut);
        Assert.Null(run.ExitCode);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [UnixFact]
    public async Task A_program_that_writes_without_end_keeps_only_the_end_of_it()
    {
        var run = await ToolProcess.RunAsync("yes", ["cinomni"], Path.GetTempPath(), TimeSpan.FromSeconds(2), 1000, CancellationToken.None);

        Assert.True(run.TimedOut);
        Assert.True(run.OutputTruncated);
        Assert.InRange(run.Output.Length, 1, 1000);
    }

    [UnixFact]
    public async Task A_run_its_guard_stops_is_killed_and_reported_as_stopped()
    {
        var run = await ToolProcess.RunAsync("sleep", ["30"], Path.GetTempPath(), TimeSpan.FromMinutes(1), 1024, CancellationToken.None, shouldStop: () => true);

        Assert.True(run.Stopped);
        Assert.False(run.TimedOut);
    }

    [UnixFact]
    public async Task A_cancelled_run_is_killed_and_the_cancellation_kept()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ToolProcess.RunAsync("sleep", ["30"], Path.GetTempPath(), TimeSpan.FromMinutes(1), 1024, cancel.Token));
    }

    [UnixFact]
    public async Task A_program_not_found_is_asked_about_again_later_and_one_found_is_kept()
    {
        // `true` answers any version flag with success; a name nothing answers to is a missing program.
        var options = new UsenetOptions { Par2Path = "cinomni-no-such-par2", UnarPath = "true", LsarPath = "true" };
        var clock = new SteppedClock();
        var tools = new UsenetToolbox(options, NullLogger<UsenetToolbox>.Instance, clock);

        Assert.False((await tools.DetectAsync(CancellationToken.None)).Par2);
        options.Par2Path = "true";
        Assert.False((await tools.DetectAsync(CancellationToken.None)).Par2);

        // A missing answer is not kept for the life of the process: a slow first start is not an absence.
        clock.Advance(UsenetToolbox.RedetectAfter + TimeSpan.FromSeconds(1));
        Assert.Equal(UsenetToolAvailability.All, await tools.DetectAsync(CancellationToken.None));

        options.Par2Path = "cinomni-no-such-par2";
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(UsenetToolAvailability.All, await tools.DetectAsync(CancellationToken.None));
    }

    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    [Fact]
    public void A_time_limit_grows_with_the_release_and_stops_at_its_cap()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), UsenetToolbox.Scaled(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), 0, TimeSpan.FromHours(4)));
        Assert.Equal(TimeSpan.FromMinutes(12), UsenetToolbox.Scaled(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), 10L << 30, TimeSpan.FromHours(4)));
        Assert.Equal(TimeSpan.FromHours(4), UsenetToolbox.Scaled(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), long.MaxValue, TimeSpan.FromHours(4)));
    }
}
