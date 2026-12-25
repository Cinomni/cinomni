using Cinomni.ReleaseParsing.Parsing;

namespace Cinomni.ReleaseParsing.Tests;

/// <summary>The title a parsed name carries is the one a person would write, not the canonical key.</summary>
public sealed class ReleaseTitleTests
{
    [Theory]
    [InlineData("The.Quiet.Mill.1999.1080p.BluRay.x264-GRP", "The Quiet Mill")]
    [InlineData("The_Quiet_Mill_(1999)", "The Quiet Mill")]
    [InlineData("The Quiet Mill (1999) [1080p]", "The Quiet Mill")]
    [InlineData("Harbour Lights - S01E02 - Low Tide", "Harbour Lights")]
    [InlineData("Harbour.Lights.S01E02.Low.Tide.720p.WEB-DL", "Harbour Lights")]
    [InlineData("S.H.O.R.E. Patrol (2004)", "S.H.O.R.E. Patrol")]
    [InlineData("Amélie Étoile (2001)", "Amélie Étoile")]
    public void Title_reads_as_it_would_be_written(string name, string expected)
    {
        var parsed = new ReleaseParser().Parse(name);

        Assert.True(parsed.IsSuccess);
        Assert.Equal(expected, parsed.Value.Title);
    }
}
