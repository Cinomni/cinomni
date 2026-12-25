namespace Cinomni.Operations.Backup;

/// <summary>A set the journal recorded as made here: its name and the hash of its dump.</summary>
public sealed record BackupFingerprint(string Stamp, string DumpSha256);

/// <summary>
/// What the journal can prove about the files in the backup folder.
/// <para>
/// A name proves nothing: another installation that writes to the same folder uses the same names, and so does a
/// set somebody copied in to restore from. The household decides about those. A database that was restored from a
/// backup knows what was made before it and nothing about what came later, so the later sets stay as well.
/// </para>
/// </summary>
/// <param name="Made">The sets this installation completed.</param>
/// <param name="Unfinished">The names of the runs it began and never saw end: a crash, or the run a restored dump was taken by.</param>
/// <param name="Failed">The names of the runs it saw fail, which left no backup behind.</param>
public sealed record BackupEvidence(
    IReadOnlySet<BackupFingerprint> Made,
    IReadOnlySet<string> Unfinished,
    IReadOnlySet<string> Failed)
{
    /// <summary>Nothing is proven, so nothing may be removed: an empty journal, or one that cannot be read.</summary>
    public static BackupEvidence None { get; } =
        new(new HashSet<BackupFingerprint>(), new HashSet<string>(), new HashSet<string>());

    /// <summary>
    /// Whether the folder has to hold a backup already. Retention always keeps the newest set, so an installation
    /// that ever completed one still has one, unless the folder is another or was emptied.
    /// </summary>
    public bool ExpectsBackups => Made.Count > 0;

    /// <summary>Whether this installation began a run of that name, so a half-written dump of that name is its own.</summary>
    public bool Began(string stamp) => Unfinished.Contains(stamp) || Failed.Contains(stamp);

    /// <summary>The same, with the set a run has just written: its journal row is closed only after retention.</summary>
    public BackupEvidence With(BackupFingerprint made) => this with { Made = Made.Append(made).ToHashSet() };
}
