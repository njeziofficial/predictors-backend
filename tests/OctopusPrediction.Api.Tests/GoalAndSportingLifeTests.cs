using OctopusPrediction.Api.Entities;
using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.LiveScores;
using OctopusPrediction.Api.Services.Scraping;

namespace OctopusPrediction.Api.Tests;

// The two sources added on 06/12/2026 to replace FotMob, read from the shape of their pages that
// day: La Liga week 15, with one match over, one at half time and one still to come.
public class GoalAndSportingLifeTests
{
    private static string Page(string json) =>
        $"""<html><body><script id="__NEXT_DATA__" type="application/json">{json}</script></body></html>""";

    private const string GoalJson = """
        {"props":{"pageProps":{"content":{"gamesets":[
          {"name":"Game Week 14","active":false,"matches":[]},
          {"name":"Game Week 15","active":true,"matches":[
            {"id":"V29i2QABqxEmzt12sqp3t","startDate":"2026-12-06T15:15:00.000Z","period":null,"status":"RESULT",
             "teamA":{"name":"Athletic Bilbao"},"teamB":{"name":"Real Madrid"},"score":{"teamA":1,"teamB":1},"penalty":null},
            {"id":"g2","startDate":"2026-12-06T17:30:00.000Z","period":{"type":"HALF_TIME","minute":45,"extra":2},"status":"LIVE",
             "teamA":{"name":"Getafe"},"teamB":{"name":"Valencia"},"score":{"teamA":0,"teamB":0},"penalty":null},
            {"id":"g3","startDate":"2026-12-06T20:00:00.000Z","period":null,"status":"FIXTURE",
             "teamA":{"name":"Atletico Madrid"},"teamB":{"name":"Real Betis"},"score":null,"penalty":null}
          ]}
        ]}}}}
        """;

    private const string SportingLifeJson = """
        {"props":{"pageProps":{"matches":[
          {"match_reference":{"id":236155},"match_date":"2026-12-06T15:15:00.000Z","state":"FULLTIME","clock":"FT",
           "competition":{"competition_reference":{"id":74},"name":"Spanish La Liga"},
           "team_score_a":{"team":{"name":"Athletic Club"},"score":[{"score":1}]},
           "team_score_b":{"team":{"name":"Real Madrid"},"score":[{"score":1}]}},
          {"match_reference":{"id":236158},"match_date":"2026-12-06T17:30:00.000Z","state":"HALFTIME","clock":"HT",
           "competition":{"competition_reference":{"id":74},"name":"Spanish La Liga"},
           "team_score_a":{"team":{"name":"Getafe"},"score":[{"score":0}]},
           "team_score_b":{"team":{"name":"Valencia"},"score":[{"score":0}]}},
          {"match_reference":{"id":236160},"match_date":"2026-12-06T20:00:00.000Z","state":"PREMATCH",
           "competition":{"competition_reference":{"id":74},"name":"Spanish La Liga"},
           "team_score_a":{"team":{"name":"Atlético de Madrid"},"score":[{"score":0}]},
           "team_score_b":{"team":{"name":"Real Betis"},"score":[{"score":0}]}},
          {"match_reference":{"id":9},"match_date":"2026-12-06T15:00:00.000Z","state":"SECONDHALF","clock":"52'",
           "competition":{"competition_reference":{"id":10},"name":"Sky Bet Championship"},
           "team_score_a":{"team":{"name":"Leeds"},"score":[{"score":2}]},
           "team_score_b":{"team":{"name":"Hull"},"score":[{"score":0}]}}
        ]}}}
        """;

    [Fact]
    public void Goal_reads_result_half_time_and_fixture_with_the_round()
    {
        var m = GoalSource.Parse(Page(GoalJson));

        Assert.Equal(3, m.Length);
        Assert.All(m, x => Assert.Equal("Round 15", x.Round));
        Assert.Equal((FixtureStatus.Ended, "1", "1"), (MatchReading.MapStatus(m[0]), m[0].ScoreHome, m[0].ScoreAway));
        Assert.Equal("2026-12-06T15:15:00Z", m[0].Time);
        Assert.Equal(FixtureStatus.HalfTime, MatchReading.MapStatus(m[1]));
        Assert.Equal(("0", "0"), (m[1].ScoreHome, m[1].ScoreAway));
        Assert.Equal(FixtureStatus.PreMatch, MatchReading.MapStatus(m[2]));
        Assert.Null(m[2].ScoreHome);
        Assert.Equal(MatchReading.FixtureId("La Liga", "Ath Bilbao", "Real Madrid"), MatchReading.FixtureId("La Liga", m[0].Home, m[0].Away));
    }

    [Theory]
    [InlineData("SECOND_HALF", "67", null, FixtureStatus.Live, 67)]
    [InlineData("FIRST_HALF", "45", "2", FixtureStatus.Live, 45)]
    [InlineData("EXTRA_TIME_FIRST_HALF", "105", null, FixtureStatus.Live, 105)]
    public void Goal_live_minute(string period, string minute, string? extra, FixtureStatus status, int expectedMinute)
    {
        var m = new ScrapedMatchDto { Home = "A", Away = "B" };
        GoalSource.Apply(m, "LIVE", period, minute, extra, "1", "0", penalties: false);

        Assert.Equal(status, MatchReading.MapStatus(m));
        Assert.Equal(expectedMinute, MatchReading.ParseMinute(m.Stage));
    }

    [Fact]
    public void Goal_called_off_and_penalties()
    {
        var off = new ScrapedMatchDto { Home = "A", Away = "B" };
        GoalSource.Apply(off, "POSTPONED", null, null, null, null, null, penalties: false);
        Assert.Equal(FixtureStatus.Postponed, MatchReading.MapStatus(off));

        var pens = new ScrapedMatchDto { Home = "A", Away = "B" };
        GoalSource.Apply(pens, "RESULT", null, null, null, "1", "1", penalties: true);
        Assert.Equal(FixtureStatus.Ended, MatchReading.MapStatus(pens));
        Assert.True(MatchReading.IsExtraTime(pens.Stage));
    }

    [Fact]
    public void Sporting_life_reads_only_its_competition_and_ignores_the_pre_match_0_0()
    {
        var m = SportingLifeSource.Parse(Page(SportingLifeJson), 74);

        Assert.Equal(3, m.Length);
        Assert.Equal((FixtureStatus.Ended, "1", "1"), (MatchReading.MapStatus(m[0]), m[0].ScoreHome, m[0].ScoreAway));
        Assert.Equal(MatchReading.FixtureId("La Liga", "Ath Bilbao", "Real Madrid"), MatchReading.FixtureId("La Liga", m[0].Home, m[0].Away));
        Assert.Equal(FixtureStatus.HalfTime, MatchReading.MapStatus(m[1]));
        Assert.Equal(FixtureStatus.PreMatch, MatchReading.MapStatus(m[2]));
        Assert.Null(m[2].ScoreHome);
        Assert.All(m, x => Assert.Null(x.Round));
    }

    [Theory]
    [InlineData("SECONDHALF", "52'", FixtureStatus.Live, 52)]
    [InlineData("SECONDHALF", "90+1'", FixtureStatus.Live, 90)]
    [InlineData("FIRSTHALF", "21'", FixtureStatus.Live, 21)]
    public void Sporting_life_live_minute(string state, string clock, FixtureStatus status, int minute)
    {
        var m = new ScrapedMatchDto { Home = "A", Away = "B" };
        SportingLifeSource.Apply(m, state, clock, "1", "0");

        Assert.Equal(status, MatchReading.MapStatus(m));
        Assert.Equal(minute, MatchReading.ParseMinute(m.Stage));
    }

    [Fact]
    public void Sporting_life_after_extra_time_and_called_off()
    {
        var aet = new ScrapedMatchDto { Home = "A", Away = "B" };
        SportingLifeSource.Apply(aet, "FULLTIME", "AET", "2", "1");
        Assert.Equal(FixtureStatus.Ended, MatchReading.MapStatus(aet));
        Assert.True(MatchReading.IsExtraTime(aet.Stage));

        var off = new ScrapedMatchDto { Home = "A", Away = "B" };
        SportingLifeSource.Apply(off, "POSTPONED", null, null, null);
        Assert.Equal(FixtureStatus.Postponed, MatchReading.MapStatus(off));
    }

    [Theory]
    [InlineData("https://www.sportinglife.com/football/fixtures-results?competition=63", 63)]
    [InlineData("https://www.sportinglife.com/football/fixtures-results", 74)]
    public void Sporting_life_competition_from_the_configured_url(string url, int id)
    {
        Assert.Equal(id, SportingLifeSource.CompetitionId(url));
        Assert.Equal("https://www.sportinglife.com/football/fixtures-results", SportingLifeSource.BaseUrl(url));
    }

    [Fact]
    public void Both_sync_the_finished_match_as_a_result()
    {
        foreach (var m in new[] { GoalSource.Parse(Page(GoalJson))[0], SportingLifeSource.Parse(Page(SportingLifeJson), 74)[0] })
            Assert.False(MatchReading.FinishedWithoutScore(m));
    }
}
