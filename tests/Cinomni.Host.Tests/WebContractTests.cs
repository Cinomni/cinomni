using System.Text.RegularExpressions;
using Cinomni.Import.Contracts;

namespace Cinomni.Host.Tests;

/// <summary>
/// Holds the client and the server to one contract by their source. Lists the web client keeps a sentence for each member of, held to the server's own: a member the client does
/// not know would reach a person as a bare name, or as nothing.
/// </summary>
public sealed class WebContractTests
{
    [Fact]
    public void The_client_knows_every_reason_a_scan_skips_an_entry_for() =>
        Assert.Equal(
            Enum.GetNames<LibrarySkipReason>().Order(StringComparer.Ordinal),
            UnionIn("LibrarySkipReason"));

    [Fact]
    public void The_client_has_words_for_every_action_the_activity_log_records()
    {
        var recorded = SourceFiles()
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"(?:AdminAuditEntry|RecordAsync)\([^;]*"))
            .SelectMany(statement => Regex.Matches(statement.Value, @"""([a-z]+\.[a-z_]+)"""))
            .Select(match => match.Groups[1].Value)
            .Distinct();

        var words = WebSource.Read("features/console/adminText.ts");
        Assert.DoesNotContain(recorded, action => !words.Contains($"'{action}': '", StringComparison.Ordinal));
    }

    [Fact]
    public void No_text_of_the_client_names_a_setting_by_its_key()
    {
        // The one name a person has to type as it is: the version, when upgrading by hand.
        string[] typed = ["CINOMNI_IMAGE_TAG"];

        var found = Directory.EnumerateFiles(WebSource.Root, "*.ts*", SearchOption.AllDirectories)
            .Where(file => !file.Contains(".test.", StringComparison.Ordinal))
            .SelectMany(file => RawKey.Matches(Comment.Replace(File.ReadAllText(file), string.Empty))
                .Where(match => !typed.Contains(match.Value))
                .Select(match => $"{Path.GetRelativePath(WebSource.Root, file)}: {match.Value}"));

        Assert.Empty(found);
    }

    [Fact]
    public void Only_what_the_operator_reads_at_the_server_names_a_setting_by_its_key()
    {
        // Refusals to start, warnings of the start and other lines of the log, and the backup command line. A key
        // is what the operator has to look for there. Everything else is read on a page, and uses the name.
        string[] atTheServer =
        [
            "BackupOptions.cs", "BackupRoot.cs", "BackupStartup.cs", "BackupStore.cs", "DecisionRetentionOptions.cs",
            "DownloadRetentionOptions.cs", "DownloadsModule.cs", "ImportService.cs", "LibraryFolderOptions.cs",
            "MetadataOptions.cs", "NotificationRetentionOptions.cs", "ObservabilityOptions.cs", "PgToolDumpRunner.cs",
            "PlaybackOptions.cs", "ReleaseParsingRetentionOptions.cs", "RetentionOptions.cs", "SearchRetentionOptions.cs",
            "SessionRetentionOptions.cs", "SidecarOptions.cs", "StartupChecks.cs", "StorageStartup.cs", "TransferOptions.cs",
        ];

        var found = SourceFiles()
            .Where(file => !atTheServer.Contains(Path.GetFileName(file)))
            .SelectMany(file => Text.Matches(Comment.Replace(File.ReadAllText(file), string.Empty))
                // A space is what tells a sentence from an identifier.
                .Where(match => match.Value.Contains(' ', StringComparison.Ordinal))
                .Where(match => RawKey.IsMatch(match.Value) || match.Value.Contains("EnvironmentVariableName", StringComparison.Ordinal))
                .Select(match => $"{Path.GetFileName(file)}: {match.Value}"));

        // The two that say why the encryption key was not loaded, which only the log repeats.
        Assert.All(found, sentence => Assert.StartsWith("SecretMasterKey.cs: ", sentence, StringComparison.Ordinal));
    }

    /// <summary>The server's own source, without what is generated.</summary>
    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(Path.GetFullPath(Path.Combine(WebSource.Root, "..", "..", "src")), "*.cs", SearchOption.AllDirectories)
            .Where(file => !Regex.IsMatch(file, @"[\\/](bin|obj|Migrations)[\\/]"));

    /// <summary>A configuration path or an environment variable.</summary>
    private static readonly Regex RawKey = new(@"\b[A-Z][A-Za-z]+(?::[A-Z][A-Za-z]+)+|\bCINOMNI_[A-Z_]+|\b[A-Z][A-Za-z]+__[A-Z][A-Za-z]+");

    private static readonly Regex Text = new(@"""(?:[^""\\\r\n]|\\.)*""");

    private static readonly Regex Comment = new(@"/\*.*?\*/|^\s*//[^\r\n]*", RegexOptions.Singleline | RegexOptions.Multiline);

    /// <summary>The members of a union of string literals in the client's types.</summary>
    private static IEnumerable<string> UnionIn(string type)
    {
        var body = Regex.Match(WebSource.Read("api/types.ts"), $@"export type {type} =(.*?)\r?\n\r?\n", RegexOptions.Singleline);
        Assert.True(body.Success, $"The client declares no type {type}.");
        return Regex.Matches(body.Groups[1].Value, "'([^']+)'").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal);
    }
}
