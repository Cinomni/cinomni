using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Cinomni.Downloads.Usenet;

/// <summary>What one run of a repair or unpacking program came to.</summary>
/// <param name="Launched">False when the program could not be started at all (not installed, not executable).</param>
/// <param name="TimedOut">The run outlived its time limit and its process tree was killed.</param>
/// <param name="Stopped">The run's guard asked for it to stop (it wrote more than it was allowed) and its tree was killed.</param>
/// <param name="ExitCode">The program's exit code, or null when it did not exit on its own.</param>
/// <param name="Output">The end of what it wrote to stdout, at most the run's output limit.</param>
/// <param name="OutputTruncated">The program wrote more than the output limit; <see cref="Output"/> is its tail.</param>
/// <param name="Errors">The end of what it wrote to stderr, at most <see cref="ToolProcess.ErrorLimit"/>.</param>
public sealed record ToolRun(
    bool Launched,
    bool TimedOut,
    bool Stopped,
    int? ExitCode,
    string Output,
    bool OutputTruncated,
    string Errors)
{
    public bool Succeeded => Launched && !TimedOut && !Stopped && ExitCode == 0;

    public static ToolRun NotLaunched { get; } = new(false, false, false, null, string.Empty, false, string.Empty);
}

/// <summary>
/// Runs par2, lsar or unar the way every external program in this module is run: an argument list
/// (never a command line, so nothing in a file name is interpreted), no shell, both pipes drained at
/// the same time so neither can fill and stall the child, a time limit, and the whole process tree
/// killed when the limit, the caller or the run's own guard says stop.
/// <para>
/// Downloads has its own copy of this plumbing because modules do not share implementations. What it
/// keeps of the output is bounded: a release is hostile input, and a program fed one can be made to
/// write without end. The end of the output is kept, because that is where par2 states its verdict.
/// </para>
/// </summary>
public static class ToolProcess
{
    /// <summary>The most of stderr a run keeps. It is for the operator's log line, not for parsing.</summary>
    public const int ErrorLimit = 16 * 1024;

    /// <summary>How often a run's guard is asked whether the run has gone too far.</summary>
    public static readonly TimeSpan GuardInterval = TimeSpan.FromMilliseconds(500);

    public static async Task<ToolRun> RunAsync(
        string program,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        int outputLimit,
        CancellationToken cancellationToken,
        Func<bool>? shouldStop = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = program,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return ToolRun.NotLaunched;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return ToolRun.NotLaunched;
        }

        // Nothing is ever typed into these programs. A closed stdin turns a password prompt into an
        // immediate failure instead of a run that waits for an answer until its time limit.
        process.StandardInput.Close();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var output = new TailBuffer(outputLimit);
        var errors = new TailBuffer(ErrorLimit);
        var reading = Task.WhenAll(
            DrainAsync(process.StandardOutput, output),
            DrainAsync(process.StandardError, errors));

        var stopped = false;
        try
        {
            if (shouldStop is null)
            {
                await process.WaitForExitAsync(limit.Token);
            }
            else
            {
                stopped = await WaitGuardedAsync(process, shouldStop, limit.Token);
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            await SettleAsync(reading);
            cancellationToken.ThrowIfCancellationRequested();
            return new ToolRun(true, true, false, null, output.Text, output.Truncated, errors.Text);
        }

        if (stopped)
        {
            Kill(process);
            await SettleAsync(reading);
            return new ToolRun(true, false, true, null, output.Text, output.Truncated, errors.Text);
        }

        await SettleAsync(reading);
        return new ToolRun(true, false, false, process.ExitCode, output.Text, output.Truncated, errors.Text);
    }

    /// <summary>Waits for the process, asking the guard every few seconds; true when the guard said stop.</summary>
    private static async Task<bool> WaitGuardedAsync(Process process, Func<bool> shouldStop, CancellationToken cancellationToken)
    {
        var exited = process.WaitForExitAsync(cancellationToken);
        while (true)
        {
            var tick = Task.Delay(GuardInterval, cancellationToken);
            if (await Task.WhenAny(exited, tick) == exited)
            {
                await exited;
                return false;
            }

            await tick;
            if (shouldStop())
            {
                return true;
            }
        }
    }

    private static async Task DrainAsync(StreamReader reader, TailBuffer buffer)
    {
        var chunk = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(chunk.AsMemory())) > 0)
            {
                buffer.Append(chunk.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The process was killed under the reader; what was read so far is what there is.
        }
    }

    /// <summary>
    /// Lets the readers finish once the process is gone, but not for ever: a grandchild that inherited
    /// the pipe and survived the kill would otherwise hold the run open.
    /// </summary>
    private static async Task SettleAsync(Task reading) =>
        await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(5)));

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It exited between the check and the kill.
        }
    }

    /// <summary>Keeps the last <c>limit</c> characters written, and whether anything was dropped.</summary>
    private sealed class TailBuffer(int limit)
    {
        private readonly StringBuilder text = new();
        private readonly object gate = new();

        public bool Truncated { get; private set; }

        public string Text
        {
            get
            {
                lock (gate)
                {
                    return text.Length > limit ? text.ToString(text.Length - limit, limit) : text.ToString();
                }
            }
        }

        public void Append(ReadOnlySpan<char> chunk)
        {
            lock (gate)
            {
                text.Append(chunk);
                if (text.Length > limit)
                {
                    Truncated = true;
                }

                // Trimmed only once it is twice the limit, so a program that writes without end costs a
                // copy per limit's worth of output rather than one per chunk.
                if (text.Length > 2 * limit)
                {
                    text.Remove(0, text.Length - limit);
                }
            }
        }
    }
}
