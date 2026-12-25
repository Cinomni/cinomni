using System.Globalization;
using Cinomni.Kernel.Storage;

namespace Cinomni.Host.Storage;

/// <summary>
/// A drill tool: pretends a storage area has a given amount of free space, so the "disk is filling up"
/// path can be exercised on a real build without filling a real disk.
/// <para>
/// It does nothing unless <c>Storage:AllowSimulation</c> is <c>true</c>. With it on, the free space of an
/// area comes from <c>Storage:SimulatedFreeBytes:&lt;Area&gt;</c> (or <c>Storage:SimulatedFreeBytes</c>
/// for every area), and from the file named by <c>Storage:SimulationFile</c> when there is one. The file
/// is re-read every second, so a drill changes the numbers by editing it and nothing restarts. Its lines
/// are <c>Area=bytes</c>, or <c>*=bytes</c> for every area; a line that does not parse is ignored.
/// </para>
/// <para>
/// The file is only read, never written, and its name is operator configuration. A simulated number is
/// reported as simulated everywhere the real one would be shown.
/// </para>
/// </summary>
internal sealed class StorageSimulation(IConfiguration configuration, TimeProvider clock)
{
    private static readonly TimeSpan FileCacheAge = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private DateTimeOffset _fileReadAt = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<string, long> _fileValues = new Dictionary<string, long>();

    /// <summary>Whether the operator switched the drill tool on.</summary>
    public bool Allowed => configuration.GetValue("Storage:AllowSimulation", false);

    /// <summary>Whether simulated numbers were configured without the switch, which are then ignored.</summary>
    public bool ConfiguredButRefused => !Allowed
        && (!string.IsNullOrWhiteSpace(configuration["Storage:SimulationFile"])
            || configuration.GetSection("Storage:SimulatedFreeBytes").Exists());

    /// <summary>The free space to pretend for <paramref name="area"/>, or <c>null</c> to use the real one.</summary>
    public long? FreeBytesFor(StorageArea area)
    {
        if (!Allowed)
        {
            return null;
        }

        var name = area.ToString();
        var values = FileValues();
        if (values.TryGetValue(name, out var fromFile) || values.TryGetValue("*", out fromFile))
        {
            return fromFile;
        }

        return Parse(configuration[$"Storage:SimulatedFreeBytes:{name}"]) ?? Parse(configuration["Storage:SimulatedFreeBytes"]);
    }

    private IReadOnlyDictionary<string, long> FileValues()
    {
        var path = configuration["Storage:SimulationFile"];
        if (string.IsNullOrWhiteSpace(path))
        {
            return _fileValues;
        }

        var now = clock.GetUtcNow();
        lock (_lock)
        {
            if (now - _fileReadAt < FileCacheAge)
            {
                return _fileValues;
            }

            _fileReadAt = now;
            _fileValues = ReadFile(path);
            return _fileValues;
        }
    }

    private static Dictionary<string, long> ReadFile(string path)
    {
        var values = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (new FileInfo(path).Length > 4096)
            {
                return values;
            }

            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && Parse(parts[1]) is { } bytes)
                {
                    values[parts[0]] = bytes;
                }
                else if (parts.Length == 1 && Parse(parts[0]) is { } all)
                {
                    values["*"] = all;
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // A drill file that is not there yet simulates nothing.
        }

        return values;
    }

    private static long? Parse(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}
