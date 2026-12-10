using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Cinomni.Playback.Encoding;

/// <summary>Samples a file with FFmpeg's cropdetect to find black bars it carries inside its picture.</summary>
public interface IPictureAreaDetector
{
    /// <summary>False when this host cannot sample at all (no FFmpeg): the file is then shown whole.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// One rectangle per requested time, in the frame's pixels, or null for a sample that could not be
    /// read. Never throws for anything the file or FFmpeg does; only cancellation escapes.
    /// </summary>
    Task<IReadOnlyList<PixelRect?>> SampleAsync(
        string path, int frameWidth, int frameHeight, IReadOnlyList<double> seconds, CancellationToken cancellationToken = default);
}

/// <summary>The detector a host without FFmpeg gets (a test host, unless it brings its own).</summary>
public sealed class UnavailablePictureAreaDetector : IPictureAreaDetector
{
    public bool IsAvailable => false;

    public Task<IReadOnlyList<PixelRect?>> SampleAsync(
        string path, int frameWidth, int frameHeight, IReadOnlyList<double> seconds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PixelRect?>>([]);
}

/// <summary>
/// Production <see cref="IPictureAreaDetector"/>: one FFmpeg per sample, argv only, no shell, the path a
/// single argument. Bounded every way a hostile file could stretch it: one detection at a time on the
/// node, <see cref="SampleTimeout"/> per sample and <see cref="TotalBudget"/> for a file, at most
/// <see cref="MaxOutputChars"/> read from a sample's stdout, and the whole process tree killed when any
/// bound is hit. stderr is drained and dropped unread; it can quote the path. Nothing FFmpeg wrote is
/// logged or kept, and neither is the path.
/// </summary>
public sealed class FfmpegPictureAreaDetector(FfmpegEncoderOptions options, ILogger<FfmpegPictureAreaDetector> logger)
    : IPictureAreaDetector, IDisposable
{
    internal static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromMinutes(2);

    /// <summary>A sample reports ~10 short lines per frame; far more than that is not cropdetect talking.</summary>
    internal const int MaxOutputChars = 64 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsAvailable => true;

    public async Task<IReadOnlyList<PixelRect?>> SampleAsync(
        string path, int frameWidth, int frameHeight, IReadOnlyList<double> seconds, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TotalBudget);

            var samples = new List<PixelRect?>(seconds.Count);
            foreach (var second in seconds)
            {
                samples.Add(budget.IsCancellationRequested
                    ? null
                    : await SampleOnceAsync(path, frameWidth, frameHeight, second, budget.Token, cancellationToken));
            }

            return samples;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<PixelRect?> SampleOnceAsync(
        string path, int frameWidth, int frameHeight, double second, CancellationToken budget, CancellationToken caller)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.BinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in CropDetect.Arguments(path, second))
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning("FFmpeg could not be started to look for black bars: {Reason}", ex.GetType().Name);
            return null;
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(budget);
        bounded.CancelAfter(SampleTimeout);
        try
        {
            var drain = DiscardAsync(process.StandardError, bounded.Token);
            var scanner = new CropMetadataScanner(frameWidth, frameHeight);
            if (!await ReadBoundedAsync(process.StandardOutput, scanner, bounded.Token))
            {
                return null;
            }

            await process.WaitForExitAsync(bounded.Token);
            await drain;
            return process.ExitCode == 0 ? scanner.Last : null;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            // A sample past its own time, or the file past its budget: that sample tells nothing.
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            Kill(process);
        }
    }

    /// <summary>Feeds stdout to the scanner. False when it passed <see cref="MaxOutputChars"/>.</summary>
    private static async Task<bool> ReadBoundedAsync(StreamReader output, CropMetadataScanner scanner, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var total = 0;
        int read;
        while ((read = await output.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxOutputChars)
            {
                return false;
            }

            scanner.Append(buffer.AsSpan(0, read));
        }

        scanner.Complete();
        return true;
    }

    private static async Task DiscardAsync(StreamReader stderr, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        try
        {
            while (await stderr.ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
            // The sample is being abandoned; the process is killed on the way out.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Exited between the check and the kill: nothing left to stop.
        }
    }
}
