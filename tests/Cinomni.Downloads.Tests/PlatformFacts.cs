using Cinomni.Downloads.Usenet;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cinomni.Downloads.Tests;

/// <summary>
/// A fact that needs to create a symbolic link, which this account may not be allowed to do.
/// <para>
/// xUnit 2.9.3 cannot report a test as skipped from inside its body, so the decision is made here,
/// where it is reported as a skip with its reason rather than as a pass that asserted nothing.
/// </para>
/// </summary>
public sealed class SymbolicLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Refusal = new(() =>
    {
        var probe = Directory.CreateTempSubdirectory("cinomni-link-probe-");
        try
        {
            File.CreateSymbolicLink(Path.Combine(probe.FullName, "link"), probe.FullName);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return ex.GetType().Name;
        }
        finally
        {
            probe.Delete(recursive: true);
        }
    });

    public SymbolicLinkFactAttribute()
    {
        if (Refusal.Value is { } refusal)
        {
            Skip = $"This account cannot create a symbolic link ({refusal}). On Windows it takes developer mode or elevation.";
        }
    }
}

/// <summary>
/// A fact that needs par2, unar and lsar, as the packaged image has them. Where one is missing it is
/// reported as skipped, naming which; a run that must prove them sets <c>CINOMNI_REQUIRE_USENET_TOOLS=1</c>,
/// and then nothing is skipped and a missing program fails the test by name.
/// </summary>
public sealed class UsenetToolsFactAttribute : FactAttribute
{
    public const string RequireVariable = "CINOMNI_REQUIRE_USENET_TOOLS";

    public UsenetToolsFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RequireVariable) != "1" && UsenetToolsPrerequisites.Missing.Value is { } missing)
        {
            Skip = $"This needs {missing} on PATH (apt install par2 unar), which this machine does not have.";
        }
    }
}

/// <summary>A fact that drives the process runner with Unix programs (sleep, yes) a Windows machine does not have.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "This drives the process runner with sleep and yes, which a Windows machine does not have.";
        }
    }
}

internal static class UsenetToolsPrerequisites
{
    /// <summary>The programs this machine lacks, or null when it has all three. Asked once.</summary>
    public static readonly Lazy<string?> Missing = new(() =>
    {
        var found = new UsenetToolbox(new UsenetOptions(), NullLogger<UsenetToolbox>.Instance)
            .DetectAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        var missing = new List<string>();
        if (!found.Par2)
        {
            missing.Add("par2");
        }

        if (!found.Unar)
        {
            missing.Add("unar");
        }

        if (!found.Lsar)
        {
            missing.Add("lsar");
        }

        return missing.Count == 0 ? null : string.Join(", ", missing);
    });
}
