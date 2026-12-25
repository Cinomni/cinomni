namespace Cinomni.Host.Tests;

/// <summary>Finds the web client's own source files, for the tests that hold it and the server to one contract.</summary>
internal static class WebSource
{
    /// <summary>The folder holding the client's source, found upwards from the test assembly.</summary>
    public static string Root { get; } = Find();

    public static string Read(string relativePath) => File.ReadAllText(Path.Combine(Root, relativePath));

    private static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var source = Path.Combine(directory.FullName, "web", "src");
            if (File.Exists(Path.Combine(source, "api", "types.ts")))
            {
                return source;
            }
        }

        throw new InvalidOperationException("web/src was not found above the test assembly.");
    }
}
