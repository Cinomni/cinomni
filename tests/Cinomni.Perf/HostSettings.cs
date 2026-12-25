using System.Security.Cryptography;

namespace Cinomni.Perf;

/// <summary>
/// The settings an installation under test is given: its own database and its own folders, nothing shared with a
/// real one. The same dictionary configures the process that seeds and the Host the run starts, so both see one world.
/// </summary>
internal sealed class HostSettings(string database, string dataRoot)
{
    public string Database { get; } = database;

    public string DataRoot { get; } = dataRoot;

    public string LibraryRoot => Path.Combine(DataRoot, "library");

    public string TranscodeRoot => Path.Combine(DataRoot, "transcodes");

    public string PreparedRoot => Path.Combine(DataRoot, "prepared");

    public string ScanRoot => Path.Combine(DataRoot, "scan");

    /// <summary>A key made once per data folder. It protects nothing real; the Host only needs one to exist.</summary>
    private string SecretKey
    {
        get
        {
            Directory.CreateDirectory(DataRoot);
            var path = Path.Combine(DataRoot, "secret");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            }

            return File.ReadAllText(path).Trim();
        }
    }

    /// <summary>Settings by configuration key ("Section:Key"); the Host process receives them as environment variables.</summary>
    public Dictionary<string, string> Values(IReadOnlyDictionary<string, string>? extra = null)
    {
        var values = new Dictionary<string, string>
        {
            ["ConnectionStrings:Cinomni"] = Defaults.ConnectionString(Database),
            ["Import:LibraryRoot"] = LibraryRoot,
            ["Downloads:Sidecar:StagingPath"] = Path.Combine(DataRoot, "downloads"),
            ["Playback:TranscodeRoot"] = TranscodeRoot,
            ["Playback:PreparedRoot"] = PreparedRoot,
            ["Backup:Root"] = Path.Combine(DataRoot, "backups"),
            ["Backup:Enabled"] = "false",
            ["Observability:Readiness:MinFreeDiskBytes"] = "1048576",
            ["Metadata:ContentRatingRegion"] = "US",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                values[key] = value;
            }
        }

        return values;
    }

    public string Secret() => SecretKey;

    public void CreateFolders()
    {
        foreach (var path in new[]
        {
            LibraryRoot, TranscodeRoot, PreparedRoot, ScanRoot, Path.Combine(DataRoot, "downloads"), Path.Combine(DataRoot, "backups"),
        })
        {
            Directory.CreateDirectory(path);
        }
    }
}
