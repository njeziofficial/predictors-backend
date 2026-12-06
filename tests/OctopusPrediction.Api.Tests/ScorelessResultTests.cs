using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OctopusPrediction.Api.Controllers;
using OctopusPrediction.Api.Data;
using OctopusPrediction.Api.Dtos.Admin;
using OctopusPrediction.Api.Entities;
using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.LiveScores;

namespace OctopusPrediction.Api.Tests;

// A match is only over once its score is known. A source reporting "finished" with no score used
// to leave the fixture Ended with no final score: every pick marked 0, and the result never looked
// for again.
public class ScorelessResultTests : IDisposable
{
    private const string LaLiga = "La Liga", Week = "la-liga-week-14";
    private static readonly DateTime Kickoff = DateTime.UtcNow.AddHours(-3);
    private readonly string _fixtureId = MatchReading.FixtureId(LaLiga, "Valencia", "Osasuna");
    private readonly Guid _player = Guid.NewGuid();
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ScorelessResultTests()
    {
        Competitions.SeedAsync(_db).GetAwaiter().GetResult();
        _db.Users.Add(new User { Id = _player, Name = "Player", Email = "player@test" });
        _db.MatchWeeks.Add(new MatchWeek { Id = Week, Name = "La Liga — Week 14", Competition = LaLiga, CompetitionId = Competitions.LaLiga });
        _db.Fixtures.Add(new Fixture
        {
            Id = _fixtureId, WeekId = Week, HomeTeam = "Valencia", AwayTeam = "Osasuna", Kickoff = Kickoff,
            Status = FixtureStatus.PreMatch,
        });
        _db.Predictions.Add(new Prediction { UserId = _player, FixtureId = _fixtureId, WeekId = Week, Outcome = OutcomeType.HomeWin });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private async Task Sync(ScrapedMatchDto m)
    {
        await new FixtureSync(_db, new ScoringService(_db), NullLogger<FixtureSync>.Instance)
            .SyncAsync([m], LaLiga, CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    // Flashscore's way of saying "finished": neither scheduled nor live.
    private static ScrapedMatchDto Finished(string? home, string? away) => new()
    {
        Home = "Valencia", Away = "Osasuna", ScoreHome = home, ScoreAway = away, Round = "Round 14",
        IsScheduled = false, IsLive = false,
    };

    private static ScrapedMatchDto FullTime(string? home, string? away) => new()
    {
        Home = "Valencia", Away = "Osasuna", ScoreHome = home, ScoreAway = away, Round = "Round 14", Stage = "FT",
    };

    private Fixture Fixture() => _db.Fixtures.AsNoTracking().Single(f => f.Id == _fixtureId);
    private int Points() => _db.Predictions.AsNoTracking().Single().PointsEarned;

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("2", null)]
    public async Task Finished_without_a_score_is_kept_open(string? home, string? away)
    {
        await Sync(Finished(home, away));

        var f = Fixture();
        Assert.Equal(FixtureStatus.Live, f.Status);
        Assert.Null(f.FinalScoreHome);
        Assert.True(MatchWindows.Contains(await MatchWindows.ForMatchesAsync(_db, DateTime.UtcNow), DateTime.UtcNow));
    }

    [Fact]
    public async Task Full_time_label_without_a_score_is_kept_open()
    {
        await Sync(FullTime(null, null));

        Assert.Equal(FixtureStatus.Live, Fixture().Status);
    }

    [Fact]
    public async Task Score_arriving_later_ends_the_match_and_marks_the_picks()
    {
        await Sync(Finished(null, null));
        await Sync(Finished("2", "1"));

        var f = Fixture();
        Assert.Equal(FixtureStatus.Ended, f.Status);
        Assert.Equal((2, 1), (f.FinalScoreHome, f.FinalScoreAway));
        Assert.Equal(2, Points());
    }

    [Fact]
    public async Task Scoreless_reading_never_wipes_a_result()
    {
        await Sync(Finished("2", "1"));
        await Sync(Finished(null, null));

        var f = Fixture();
        Assert.Equal(FixtureStatus.Ended, f.Status);
        Assert.Equal((2, 1), (f.FinalScoreHome, f.FinalScoreAway));
        Assert.Equal(2, Points());
    }

    [Fact]
    public async Task Fixture_already_ended_without_a_score_takes_the_score_when_one_comes()
    {
        var stuck = _db.Fixtures.Single(f => f.Id == _fixtureId);
        stuck.Status = FixtureStatus.Ended;
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        Assert.NotEmpty(await MatchWindows.CatchUpAsync(_db, DateTime.UtcNow));

        await Sync(Finished("2", "1"));

        Assert.Equal((2, 1), (Fixture().FinalScoreHome, Fixture().FinalScoreAway));
        Assert.Equal(2, Points());
        Assert.Empty(await MatchWindows.CatchUpAsync(_db, DateTime.UtcNow));
    }

    private static ScrapedMatchDto InPlay(string? home, string? away, string stage) => new()
    {
        Home = "Valencia", Away = "Osasuna", ScoreHome = home, ScoreAway = away, Round = "Round 14",
        IsScheduled = false, IsLive = true, Stage = stage,
    };

    // One source gave 2–1, then another listed the match in play with no score: players saw "vs".
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("2", null)]
    public async Task In_play_without_a_score_keeps_the_score_already_known(string? home, string? away)
    {
        await Sync(InPlay("2", "1", "44'"));
        await Sync(InPlay(home, away, "45'"));

        var f = Fixture();
        Assert.Equal(FixtureStatus.Live, f.Status);
        Assert.Equal((2, 1), (f.LiveScoreHome, f.LiveScoreAway));
        Assert.Equal(45, f.LiveMinute);
    }

    [Fact]
    public async Task In_play_score_still_changes_when_a_source_gives_one()
    {
        await Sync(InPlay("2", "1", "44'"));
        await Sync(InPlay("2", "2", "60'"));

        Assert.Equal((2, 2), (Fixture().LiveScoreHome, Fixture().LiveScoreAway));
    }

    [Fact]
    public async Task Admin_cannot_mark_a_match_ended_without_its_score()
    {
        var controller = new AdminFixturesController(_db, new ScoringService(_db));

        var refused = await controller.UpdateFixture(_fixtureId,
            new UpdateFixtureRequest("Valencia", "Osasuna", Kickoff, "ended", null, null, null));
        Assert.IsType<BadRequestObjectResult>(refused);
        Assert.Equal(FixtureStatus.PreMatch, Fixture().Status);

        var saved = await controller.UpdateFixture(_fixtureId,
            new UpdateFixtureRequest("Valencia", "Osasuna", Kickoff, "ended", 2, 1, null));
        Assert.IsType<OkObjectResult>(saved);
        _db.ChangeTracker.Clear();
        Assert.Equal(2, Points());
    }
}
