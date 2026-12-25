using System.Diagnostics;
using System.Globalization;

namespace Cinomni.Perf;

/// <summary>One reading of the Host process: CPU it has used and what it holds, from /proc, so nothing is estimated.</summary>
internal readonly record struct ProcessReading(
    double CpuSeconds, long RssBytes, long PeakRssBytes, int Threads, DateTimeOffset At, double ChildrenCpuSeconds = 0)
{
    /// <summary>CPU of the process and of everything it started: finished children as the kernel counts them, live ones as they run.</summary>
    public double TreeCpuSeconds => CpuSeconds + ChildrenCpuSeconds;
}

/// <summary>
/// A Host started as its own process against the run's database and folders. The tool never shares a process with what
/// it measures, so memory, CPU and the children it spawns are the product's alone.
/// </summary>
internal sealed class HostProcess : IAsyncDisposable
{
    private const double ClockTicksPerSecond = 100;

    private Process? _process;

    public HostProcess(string hostDll, HostSettings settings, int port, string logPath, IReadOnlyDictionary<string, string>? extra = null)
    {
        HostDll = hostDll;
        Settings = settings;
        Port = port;
        LogPath = logPath;
        Extra = extra ?? new Dictionary<string, string>();
    }

    public string HostDll { get; }

    public HostSettings Settings { get; }

    public int Port { get; }

    public string LogPath { get; }

    public IReadOnlyDictionary<string, string> Extra { get; }

    public int Pid => _process?.Id ?? throw new InvalidOperationException("The Host is not running.");

    public Uri BaseAddress => new($"http://127.0.0.1:{Port}");

    /// <summary>Starts the process and waits until it answers its readiness check; returns how long that took.</summary>
    public async Task<TimeSpan> StartAsync(TimeSpan timeout)
    {
        var info = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = Path.GetDirectoryName(HostDll)!,
            UseShellExecute = false,
        };

        // bash, because sh drops variable names that are not shell identifiers (the logging category names are). exec replaces the shell, so the process id is the Host's own, and its output goes to a file we can read later.
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("exec dotnet \"$0\" > \"$1\" 2>&1");
        info.ArgumentList.Add(HostDll);
        info.ArgumentList.Add(LogPath);

        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        info.Environment["ASPNETCORE_URLS"] = BaseAddress.ToString().TrimEnd('/');
        info.Environment["CINOMNI_SECRET_KEY"] = Settings.Secret();
        info.Environment["DOTNET_TieredPGO"] = "1";
        foreach (var (key, value) in Settings.Values(Extra))
        {
            info.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        var watch = Stopwatch.StartNew();
        _process = Process.Start(info) ?? throw new InvalidOperationException("The Host did not start.");

        using var client = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(2) };
        while (watch.Elapsed < timeout)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException($"The Host exited with {_process.ExitCode} before it was ready; see {LogPath}.");
            }

            try
            {
                using var response = await client.GetAsync("/health/ready");
                if (response.IsSuccessStatusCode)
                {
                    return watch.Elapsed;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                // Not listening yet.
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"The Host was not ready within {timeout.TotalSeconds:F0}s; see {LogPath}.");
    }

    public ProcessReading Read()
    {
        var own = ReadPid(Pid);
        var live = 0.0;
        foreach (var (pid, _) in Descendants())
        {
            try
            {
                live += ReadPid(pid).CpuSeconds;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
            {
                // It ended between the listing and the reading.
            }
        }

        return own with { ChildrenCpuSeconds = FinishedChildrenSeconds(Pid) + live };
    }

    public static double FinishedChildrenSecondsOf(int pid) => FinishedChildrenSeconds(pid);

    private static double FinishedChildrenSeconds(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return (double.Parse(fields[13], CultureInfo.InvariantCulture) + double.Parse(fields[14], CultureInfo.InvariantCulture)) / ClockTicksPerSecond;
    }

    public static ProcessReading ReadPid(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");

        // The command name may hold spaces and parentheses; the fields that matter come after the last one.
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        var user = double.Parse(fields[11], CultureInfo.InvariantCulture);
        var system = double.Parse(fields[12], CultureInfo.InvariantCulture);
        long rss = 0;
        long peak = 0;
        var threads = 0;
        foreach (var line in File.ReadLines($"/proc/{pid}/status"))
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
            {
                rss = Kilobytes(line);
            }
            else if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
            {
                peak = Kilobytes(line);
            }
            else if (line.StartsWith("Threads:", StringComparison.Ordinal))
            {
                threads = int.Parse(line.Split(':')[1].Trim(), CultureInfo.InvariantCulture);
            }
        }

        return new ProcessReading((user + system) / ClockTicksPerSecond, rss, peak, threads, DateTimeOffset.UtcNow);
    }

    /// <summary>Forgets the most memory the process has held, so that <see cref="ProcessReading.PeakRssBytes"/> counts from here.</summary>
    public void ResetPeakMemory() => File.WriteAllText($"/proc/{Pid}/clear_refs", "5");

    private static long Kilobytes(string line) =>
        long.Parse(line.Split(':')[1].Trim().Split(' ')[0], CultureInfo.InvariantCulture) * 1024;

    /// <summary>Every live process that descends from the Host: the FFmpeg and ffprobe it spawned, and anything they spawned.</summary>
    public IReadOnlyList<(int Pid, string Name)> Descendants() => DescendantsOf(Pid);

    public static IReadOnlyList<(int Pid, string Name)> DescendantsOf(int root)
    {
        var parents = new Dictionary<int, List<(int Pid, string Name)>>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText($"{directory}/stat");
                var open = stat.IndexOf('(', StringComparison.Ordinal);
                var close = stat.LastIndexOf(')');
                var name = stat[(open + 1)..close];
                var parent = int.Parse(stat[(close + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
                if (!parents.TryGetValue(parent, out var list))
                {
                    parents[parent] = list = [];
                }

                list.Add((pid, name));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
            {
                // The process ended while it was being read.
            }
        }

        var found = new List<(int, string)>();
        var queue = new Queue<int>([root]);
        while (queue.Count > 0)
        {
            if (!parents.TryGetValue(queue.Dequeue(), out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                found.Add(child);
                queue.Enqueue(child.Pid);
            }
        }

        return found;
    }

    public async Task StopAsync()
    {
        if (_process is null || _process.HasExited)
        {
            return;
        }

        Process.Start("kill", ["-TERM", _process.Id.ToString(CultureInfo.InvariantCulture)])?.WaitForExit();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await _process.WaitForExitAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _process?.Dispose();
    }
}
