using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Cinomni.Host.Updates;
using Cinomni.Operations.Settings;
using Microsoft.Extensions.Configuration;

namespace Cinomni.Host.Tests;

/// <summary>Order of versions, what each channel holds, and which entries of a list are believed.</summary>
public sealed class ReleaseVersionTests
{
    [Fact]
    public void Versions_follow_the_precedence_of_semantic_versioning()
    {
        // Oldest first. The middle block is the example the specification itself gives.
        string[] ordered =
        [
            "0.0.9",
            "0.1.0-alpha",
            "0.1.0-alpha.1",
            "0.1.0-alpha.9",
            "0.1.0-alpha.10",
            "0.1.0-alpha.99999999999999999999",
            "0.1.0-beta.1",
            "0.1.0-rc.1",
            "0.1.0",
            "0.1.1-alpha.1",
            "0.2.0",
            "0.10.0",
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
        ];

        for (var i = 0; i < ordered.Length; i++)
        {
            for (var j = 0; j < ordered.Length; j++)
            {
                Assert.True(
                    Math.Sign(Version(ordered[i]).CompareTo(Version(ordered[j]))) == Math.Sign(i.CompareTo(j)),
                    $"{ordered[i]} against {ordered[j]}");
            }
        }
    }

    [Fact]
    public void Build_metadata_is_read_and_says_nothing_about_order()
    {
        var stamped = Version("0.1.0-alpha.5+0123456789abcdef0123456789abcdef01234567");

        Assert.Equal("0.1.0-alpha.5", stamped.ToString());
        Assert.Equal(0, stamped.CompareTo(Version("0.1.0-alpha.5")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-alpha..1")]
    [InlineData("1.2.3-alpha.01")]
    [InlineData("1.2.3-alpha_1")]
    [InlineData("1.2.3 ")]
    [InlineData("1.2.3\n")]
    [InlineData("1.2.99999999999")]
    [InlineData("1.2.3-alpha/../../evil")]
    [InlineData("١.2.3")]
    public void What_is_not_a_version_is_refused(string? text)
    {
        Assert.False(SemanticVersion.TryParse(text, out _));
    }

    [Fact]
    public void A_version_longer_than_any_real_one_is_refused()
    {
        Assert.False(SemanticVersion.TryParse("1.0.0-" + new string('a', 200), out _));
    }

    [Fact]
    public void Each_channel_holds_what_it_says_and_everything_the_calmer_one_does()
    {
        string[] versions = ["1.0.0", "1.1.0-rc.1", "1.1.0-beta.2", "1.1.0-alpha.3", "1.1.0-nightly.4"];

        string[] In(ReleaseChannel channel) => versions.Where(v => channel.Includes(Version(v))).ToArray();

        Assert.Empty(In(ReleaseChannel.Off));
        Assert.Equal(["1.0.0"], In(ReleaseChannel.Stable));
        Assert.Equal(["1.0.0", "1.1.0-rc.1", "1.1.0-beta.2"], In(ReleaseChannel.Beta));
        Assert.Equal(versions, In(ReleaseChannel.Alpha));
    }

    [Theory]
    [InlineData(null, null, "Off")]
    [InlineData(null, "alpha", "Alpha")]
    [InlineData("stable", null, "Stable")]
    [InlineData("Beta", null, "Beta")]
    [InlineData("nightly", null, "Off")]
    [InlineData("3", null, "Off")]
    [InlineData("off", "alpha", "Off")] // The deployment's word wins over the console's.
    [InlineData("", "alpha", "Alpha")] // An empty variable is nobody's word.
    public void The_channel_is_off_unless_somebody_names_one(string? environment, string? stored, string expected)
    {
        var configuration = new ConfigurationBuilder();
        if (environment is not null)
        {
            configuration.AddCommandLine([$"--Updates:Channel={environment}"]);
        }

        var values = ImmutableDictionary<string, string>.Empty;
        var snapshot = new SettingsSnapshot(1, stored is null ? values : values.Add("updates.channel", stored));

        var options = ReleaseCheckOptions.Bind(new SettingsView(snapshot, configuration.Build()));

        Assert.Equal(expected, options.Channel.ToString());
    }

    [Fact]
    public void Drafts_are_left_out_and_the_rest_come_newest_first()
    {
        var releases = Parse(
            ScriptedGitHub.Release("0.1.0-alpha.9"),
            ScriptedGitHub.Release("0.2.0", draft: true),
            ScriptedGitHub.Release("0.1.0-alpha.10"));

        Assert.Equal(["0.1.0-alpha.10", "0.1.0-alpha.9"], releases!);
    }

    [Fact]
    public void A_malformed_entry_is_left_out_without_costing_the_others()
    {
        Dictionary<string, object?> Broken(string key, object? value)
        {
            var entry = ScriptedGitHub.Release("9.9.9");
            entry[key] = value;
            return entry;
        }

        Dictionary<string, object?> Without(string key)
        {
            var entry = ScriptedGitHub.Release("9.9.9");
            entry.Remove(key);
            return entry;
        }

        var releases = Parse(
            ScriptedGitHub.Release("0.1.0-alpha.5"),
            // Tags that are not exactly a version.
            Broken("tag_name", "v9.9.9"),
            Broken("tag_name", "9.9.9+build"),
            Broken("tag_name", "latest"),
            Broken("tag_name", "9.9.9/../../../evil"),
            Broken("tag_name", 9),
            Broken("tag_name", null),
            Without("tag_name"),
            // The flag and the tag contradict each other, in both directions.
            ScriptedGitHub.Release("9.9.9", prerelease: true),
            ScriptedGitHub.Release("9.9.9-alpha.1", prerelease: false),
            // Wrong types and missing fields.
            Broken("prerelease", "false"),
            Without("prerelease"),
            Broken("draft", 0),
            Without("draft"),
            Broken("published_at", null),
            Broken("published_at", 1234567890),
            Broken("published_at", "last Tuesday"),
            Broken("body", new { text = "notes" }),
            // Notes longer than GitHub itself stores.
            Broken("body", new string('x', ReleaseListParser.MaxNotesLength + 1)),
            // Not objects at all.
            null,
            "9.9.9",
            new object[] { 1 });

        Assert.Equal(["0.1.0-alpha.5"], releases!);
    }

    [Fact]
    public void Text_that_is_not_valid_unicode_only_costs_its_own_entry()
    {
        var good = JsonSerializer.Serialize(ScriptedGitHub.Release("0.1.0-alpha.5"));
        var json = $$"""[{{good}},{"draft":false,"prerelease":false,"tag_name":"\ud800"}]""";

        Assert.True(ReleaseListParser.TryParse(Encoding.UTF8.GetBytes(json), out var releases));
        Assert.Equal("0.1.0-alpha.5", Assert.Single(releases).Version.ToString());
    }

    [Fact]
    public void Notes_as_long_as_GitHub_allows_and_no_notes_are_both_fine()
    {
        var longest = ScriptedGitHub.Release("0.1.0");
        longest["body"] = new string('x', ReleaseListParser.MaxNotesLength);
        var none = ScriptedGitHub.Release("0.1.1");
        none["body"] = null;

        Assert.Equal(["0.1.1", "0.1.0"], Parse(longest, none)!);
    }

    [Fact]
    public void A_list_without_releases_is_an_answer_and_one_that_says_nothing_readable_is_not()
    {
        Assert.Empty(Parse()!);
        Assert.Empty(Parse(ScriptedGitHub.Release("1.0.0", draft: true))!);

        // Every entry unusable: the format changed, which is not the same as "there are no releases".
        Assert.Null(Parse(ScriptedGitHub.Release("v1.0.0"), ScriptedGitHub.Release("v1.1.0")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"message\":\"Not Found\"}")]
    [InlineData("<html><body>Sign in to the network</body></html>")]
    [InlineData("[{\"tag_name\":\"1.0.0\"")]
    public void An_answer_that_is_not_a_list_is_unreadable(string body)
    {
        Assert.False(ReleaseListParser.TryParse(Encoding.UTF8.GetBytes(body), out _));
    }

    [Fact]
    public void A_deeply_nested_answer_is_unreadable_instead_of_a_crash()
    {
        var body = new string('[', 100_000);

        Assert.False(ReleaseListParser.TryParse(Encoding.UTF8.GetBytes(body), out _));
    }

    [Fact]
    public void Only_as_many_releases_as_one_page_holds_are_kept()
    {
        var releases = Parse(Enumerable.Range(0, 300).Select(n => (object)ScriptedGitHub.Release($"0.1.{n}")).ToArray());

        Assert.Equal(ReleaseListParser.MaxReleases, releases!.Count);
        Assert.Equal("0.1.299", releases[0]);
    }

    [Fact]
    public void The_link_to_the_notes_is_written_from_the_version_and_never_taken_from_the_answer()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new[] { ScriptedGitHub.Release("0.1.0-alpha.6") });

        Assert.True(ReleaseListParser.TryParse(json, out var releases));
        Assert.Equal(
            "https://github.com/Cinomni/cinomni/releases/tag/0.1.0-alpha.6",
            Assert.Single(releases).NotesUrl);
    }

    private static SemanticVersion Version(string text)
    {
        Assert.True(SemanticVersion.TryParse(text, out var version), text);
        return version;
    }

    private static List<string>? Parse(params object?[] entries) =>
        ReleaseListParser.TryParse(JsonSerializer.SerializeToUtf8Bytes(entries), out var releases)
            ? releases.Select(release => release.Version.ToString()).ToList()
            : null;
}
