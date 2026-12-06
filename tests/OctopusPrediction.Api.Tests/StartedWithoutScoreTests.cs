using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.LiveScores;

namespace OctopusPrediction.Api.Tests;

// Which rows send the scraper to the other sources for a score: any match that has kicked off
// and came without one. A match in play used to be left out, so a source listing it with no score
// left players looking at "vs" for the rest of the match.
public class StartedWithoutScoreTests
{
    private static ScrapedMatchDto Row(bool? scheduled, bool? live, string? stage, string? home, string? away) => new()
    {
        Home = "Atletico Madrid", Away = "Real Betis", IsScheduled = scheduled, IsLive = live, Stage = stage,
        ScoreHome = home, ScoreAway = away,
    };

    [Theory]
    [InlineData(false, true, "45'", null, null)]
    [InlineData(false, true, "HT", null, null)]
    [InlineData(false, true, "67'", "2", null)]
    [InlineData(false, false, null, null, null)]
    public void Started_match_without_a_score_is_looked_up(bool? scheduled, bool? live, string? stage, string? home, string? away) =>
        Assert.True(MatchReading.StartedWithoutScore(Row(scheduled, live, stage, home, away)));

    [Theory]
    [InlineData(false, true, "45'", "2", "1")]
    [InlineData(false, false, null, "2", "1")]
    [InlineData(true, false, null, null, null)]
    public void Scored_or_unstarted_match_is_not_looked_up(bool? scheduled, bool? live, string? stage, string? home, string? away) =>
        Assert.False(MatchReading.StartedWithoutScore(Row(scheduled, live, stage, home, away)));
}
