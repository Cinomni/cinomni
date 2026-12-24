using System.Text.RegularExpressions;
using Cinomni.Import.Contracts;

namespace Cinomni.Host.Tests;

/// <summary>
/// Lists the web client keeps a sentence for each member of, held to the server's own: a member the client does
/// not know would reach a person as a bare name, or as nothing.
/// </summary>
public sealed class WebContractTests
{
    [Fact]
    public void The_client_knows_every_reason_a_scan_skips_an_entry_for() =>
        Assert.Equal(
            Enum.GetNames<LibrarySkipReason>().Order(StringComparer.Ordinal),
            UnionIn("LibrarySkipReason"));

    /// <summary>The members of a union of string literals in the client's types.</summary>
    private static IEnumerable<string> UnionIn(string type)
    {
        var body = Regex.Match(WebSource.Read("api/types.ts"), $@"export type {type} =(.*?)\r?\n\r?\n", RegexOptions.Singleline);
        Assert.True(body.Success, $"The client declares no type {type}.");
        return Regex.Matches(body.Groups[1].Value, "'([^']+)'").Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal);
    }
}
