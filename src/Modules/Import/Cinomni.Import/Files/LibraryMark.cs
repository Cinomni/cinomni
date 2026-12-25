using System.Text;

namespace Cinomni.Import.Files;

/// <summary>
/// The small file at the top of the library that says it is the library. It lies on the volume and not under
/// it, so it is there exactly when the volume is: the empty folder a disk is mounted on, and any other folder
/// that takes the library's place, do not have it.
/// </summary>
internal static class LibraryMark
{
    public const string FileName = ".cinomni-library";

    private const string Title = "cinomni-library";
    private const int MaxBytes = 4096;

    /// <summary>
    /// The id a folder is marked with, or null when it has no mark that says one. An
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when nobody can tell.
    /// </summary>
    public static Guid? Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        switch (FileStats.TryRead(path, followLinks: false, out var stat))
        {
            case FileStatOutcome.Gone:
                return null;
            case FileStatOutcome.Unknown:
                throw new IOException("Nobody can tell whether the library folder is marked.");
        }

        if (stat.Kind != FileStatKind.File)
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[MaxBytes];
        var read = stream.ReadAtLeast(buffer, MaxBytes, throwOnEndOfStream: false);
        return Parse(Encoding.UTF8.GetString(buffer, 0, read));
    }

    /// <summary>
    /// Marks a folder that has no mark. False when it turns out to have one, which is then left as it is.
    /// </summary>
    public static bool Write(string folder, Guid id)
    {
        var path = Path.Combine(folder, FileName);

        // Written whole under another name first: a mark that was cut short would say nothing for ever.
        var unfinished = Path.Combine(folder, $".cinomni-{id:N}.unfinished");
        try
        {
            using (var stream = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(Format(id)));
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path) && Read(folder) is null)
            {
                File.Delete(path);
            }

            File.Move(unfinished, path, overwrite: false);
            return true;
        }
        catch (IOException) when (IsMarked(folder))
        {
            return false;
        }
        finally
        {
            TryDelete(unfinished);
        }
    }

    internal static string Format(Guid id) =>
        $"{Title} {id:D}\n\n"
        + "This file tells Cinomni that this folder is its library and that its disk is mounted.\n"
        + "Leave it here, and take it along when the library is moved to another disk.\n";

    internal static Guid? Parse(string text)
    {
        var line = text.AsSpan();
        var end = line.IndexOfAny('\r', '\n');
        line = (end < 0 ? line : line[..end]).Trim();
        return line.StartsWith(Title, StringComparison.Ordinal) && Guid.TryParseExact(line[Title.Length..].Trim(), "D", out var id) && id != Guid.Empty
            ? id
            : null;
    }

    private static bool IsMarked(string folder)
    {
        try
        {
            return Read(folder) is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It says nothing by itself, and the next attempt with the same id writes over it.
        }
    }
}
