using System.Text.RegularExpressions;

namespace Cinomni.Host.Tests;

/// <summary>
/// Keeps <c>tests/BETA-JOURNEYS.md</c> honest. It says nothing about what a journey does; it asserts that the
/// page cannot rot: every case of the beta matrix has a row, every test a row cites still exists, a case that
/// claims the browser layer cites a browser journey, and no browser journey is left out of the page.
/// <para>
/// A citation is <c>`path/from/the/repository/root#text`</c>: the file has to exist and, when text follows the
/// <c>#</c>, contain it. That is what turns a renamed or deleted test into a build failure instead of a page
/// that quietly claims coverage nobody has.
/// </para>
/// </summary>
public sealed partial class BetaJourneysCoverageTests
{
    private static readonly string[] ExpectedCases =
    [
        .. Enumerable.Range(1, 25).Select(n => $"T{n:D2}"),
        "C1",
    ];

    private static readonly string[] Statuses = ["Covered", "Partly", "Pending"];

    private static readonly DirectoryInfo RepositoryRoot = FindRepositoryRoot();

    private sealed record Row(string Case, string Journey, string Status, string Layers, string ProvedBy, string NotCovered);

    [Fact]
    public void Every_case_of_the_matrix_has_exactly_one_row_with_a_known_status()
    {
        var rows = Rows();

        Assert.Equal(ExpectedCases, rows.Select(r => r.Case));
        foreach (var row in rows)
        {
            Assert.Contains(row.Status, Statuses);
            Assert.False(string.IsNullOrWhiteSpace(row.Journey), $"{row.Case} names no journey.");
        }
    }

    [Fact]
    public void A_case_that_is_not_fully_covered_says_what_is_missing_and_a_pending_one_says_what_it_waits_for()
    {
        foreach (var row in Rows().Where(r => r.Status != "Covered"))
        {
            Assert.False(
                string.IsNullOrWhiteSpace(row.NotCovered),
                $"{row.Case} is {row.Status} but does not say what is not covered.");
        }

        foreach (var row in Rows().Where(r => r.Status == "Covered"))
        {
            Assert.NotEmpty(Citations(row));
        }
    }

    [Fact]
    public void Every_test_a_row_cites_still_exists()
    {
        foreach (var row in Rows())
        {
            foreach (var (path, fragment) in Citations(row))
            {
                var file = Path.Combine(RepositoryRoot.FullName, path.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(file), $"{row.Case} cites {path}, which does not exist.");
                if (fragment.Length > 0)
                {
                    Assert.True(
                        File.ReadAllText(file).Contains(fragment, StringComparison.Ordinal),
                        $"{row.Case} cites '{fragment}' in {path}, which no longer contains it.");
                }
            }
        }
    }

    [Fact]
    public void A_case_that_claims_the_browser_layer_cites_a_journey_and_every_journey_is_cited()
    {
        foreach (var row in Rows().Where(r => r.Layers.Contains("Browser", StringComparison.Ordinal)))
        {
            Assert.Contains(Citations(row), c => c.Path.StartsWith(SpecsPrefix, StringComparison.Ordinal));
        }

        var cited = Rows().SelectMany(Citations).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var journeys = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot.FullName, "tests", "e2e", "specs"), "*.spec.ts")
            .Select(f => $"{SpecsPrefix}{Path.GetFileName(f)}")
            .ToList();

        Assert.NotEmpty(journeys);
        foreach (var journey in journeys)
        {
            Assert.True(cited.Contains(journey), $"{journey} is cited by no row of tests/BETA-JOURNEYS.md.");
        }
    }

    [Fact]
    public void A_journey_is_named_after_the_case_it_proves()
    {
        var cases = Rows().Select(r => r.Case).ToHashSet(StringComparer.Ordinal);
        foreach (var row in Rows())
        {
            foreach (var (path, _) in Citations(row).Where(c => c.Path.StartsWith(SpecsPrefix, StringComparison.Ordinal)))
            {
                var name = Path.GetFileName(path);
                Assert.True(
                    cases.Contains(name[..3]) || cases.Contains(name[..2]),
                    $"{name} does not start with the id of a case of the matrix.");
                Assert.True(name.StartsWith(row.Case, StringComparison.Ordinal) || Regex.IsMatch(name, $"^T\\d\\d-{row.Case}-"),
                    $"{row.Case} cites {name}, which is named after another case.");
            }
        }
    }

    private const string SpecsPrefix = "tests/e2e/specs/";

    private static List<Row> Rows()
    {
        var table = File.ReadAllLines(Path.Combine(RepositoryRoot.FullName, "tests", "BETA-JOURNEYS.md"))
            .Where(line => line.StartsWith("| ", StringComparison.Ordinal))
            .Select(line => line.Trim().Trim('|').Split(" | ").Select(cell => cell.Trim()).ToArray())
            .Where(cells => cells.Length == 6 && (cells[0].StartsWith('T') || cells[0] == "C1") && char.IsAsciiDigit(cells[0][^1]))
            .Select(cells => new Row(cells[0], cells[1], cells[2], cells[3], cells[4], cells[5]))
            .ToList();
        return table;
    }

    private static List<(string Path, string Fragment)> Citations(Row row) =>
        CitationPattern().Matches(row.ProvedBy)
            .Select(m => m.Groups[1].Value)
            .Select(value => value.Split('#', 2))
            .Select(parts => (parts[0], parts.Length > 1 ? parts[1] : string.Empty))
            .ToList();

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CitationPattern();

    private static DirectoryInfo FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "tests", "BETA-JOURNEYS.md")))
            {
                return directory;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate tests/BETA-JOURNEYS.md above the test binary.");
    }
}
