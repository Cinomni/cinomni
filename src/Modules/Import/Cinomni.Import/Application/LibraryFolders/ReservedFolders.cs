namespace Cinomni.Import.Application.LibraryFolders;

/// <param name="Purpose">What Cinomni keeps there, in the words of the message that names it.</param>
public sealed record ReservedFolder(string Purpose, string Path);

/// <summary>
/// The folders Cinomni writes in for its own purposes: downloads in progress, converted copies, backups.
/// None of them may be adopted or lie inside a folder that is, because Cinomni deletes in all of them.
/// Only the composition root knows them all, so it is the one that answers.
/// </summary>
public interface IReservedFolders
{
    IReadOnlyList<ReservedFolder> List();
}

/// <summary>What Import knows by itself, for a composition that adds nothing.</summary>
internal sealed class ImportReservedFolders(ImportOptions options) : IReservedFolders
{
    public IReadOnlyList<ReservedFolder> List() =>
        string.IsNullOrWhiteSpace(options.StagingRoot) ? [] : [new ReservedFolder("downloads", options.StagingRoot)];
}
