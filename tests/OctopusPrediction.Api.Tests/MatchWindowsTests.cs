using Microsoft.EntityFrameworkCore;
using OctopusPrediction.Api.Data;
using OctopusPrediction.Api.Entities;
using OctopusPrediction.Api.Services;

namespace OctopusPrediction.Api.Tests;

// The Worker keeps the backend awake only during these windows. A match whose own window closed
// without a result gets catch-up windows, so a missed full time is still read and scored.
public class MatchWindowsTests : IDisposable
{
    // 10:15 UTC: catch-up slots fall at 10:00, 12:00, 14:00...
    private static readonly DateTime Now = new(2026, 11, 29, 10, 15, 0, DateTimeKind.Utc);
    private const string Week = "la-liga-week-14";
    private readonly AppDbContext _db;

    public MatchWindowsTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Competitions.SeedAsync(_db).GetAwaiter().GetResult();
        _db.MatchWeeks.Add(new MatchWeek
        {
            Id = Week, Name = "La Liga — Week 14", Competition = "La Liga", CompetitionId = Competitions.LaLiga,
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    // An ended fixture gets a score: one without is still waiting for its result (ScorelessResultTests).
    private void AddFixture(string id, DateTime kickoff, FixtureStatus status, string weekId = Week)
    {
        var score = status == FixtureStatus.Ended ? 1 : (int?)null;
        _db.Fixtures.Add(new Fixture
        {
            Id = id, WeekId = weekId, HomeTeam = id, AwayTeam = "Away", Kickoff = kickoff, Status = status,
            FinalScoreHome = score, FinalScoreAway = score,
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task No_catch_up_when_every_past_match_has_a_result()
    {
        AddFixture("ended", Now.AddHours(-20), FixtureStatus.Ended);
        AddFixture("postponed", Now.AddHours(-20), FixtureStatus.Postponed);
        AddFixture("upcoming", Now.AddHours(5), FixtureStatus.PreMatch);

        Assert.Empty(await MatchWindows.CatchUpAsync(_db, Now));
    }

    [Fact]
    public async Task No_catch_up_while_the_match_still_has_its_own_window()
    {
        AddFixture("just-started", Now.AddHours(-1), FixtureStatus.PreMatch);
        AddFixture("long-live", Now.AddHours(-5), FixtureStatus.Live);

        Assert.Empty(await MatchWindows.CatchUpAsync(_db, Now));
    }

    [Fact]
    public async Task Match_never_seen_to_finish_gets_spaced_windows_for_three_days()
    {
        var kickoff = Now.AddHours(-20);
        AddFixture("missed", kickoff, FixtureStatus.PreMatch);

        var windows = await MatchWindows.CatchUpAsync(_db, Now);

        // The slot on now first, then one every two hours, each 30 minutes long.
        Assert.Equal(new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc), windows[0].Start);
        Assert.All(windows, w => Assert.Equal(MatchWindows.CatchUpLength, w.End - w.Start));
        Assert.All(windows.Zip(windows.Skip(1)), p => Assert.Equal(MatchWindows.CatchUpEvery, p.Second.Start - p.First.Start));
        Assert.True(windows[^1].Start < kickoff + MatchWindows.CatchUpLookback);
        Assert.True(windows[^1].Start + MatchWindows.CatchUpEvery >= kickoff + MatchWindows.CatchUpLookback);
        Assert.True(MatchWindows.Contains(windows, Now));
    }

    [Fact]
    public async Task Match_stuck_live_past_its_window_gets_catch_up()
    {
        AddFixture("stuck-live", Now.AddHours(-7), FixtureStatus.Live);

        Assert.NotEmpty(await MatchWindows.CatchUpAsync(_db, Now));
    }

    [Fact]
    public async Task Gives_up_three_days_after_kickoff()
    {
        AddFixture("old", Now - MatchWindows.CatchUpLookback - TimeSpan.FromMinutes(1), FixtureStatus.PreMatch);

        Assert.Empty(await MatchWindows.CatchUpAsync(_db, Now));
    }

    [Fact]
    public async Task Competition_switched_off_gets_no_catch_up()
    {
        var ucl = await _db.Competitions.FindAsync(Competitions.ChampionsLeague);
        ucl!.Enabled = false;
        _db.MatchWeeks.Add(new MatchWeek
        {
            Id = "champions-league-week-5", Name = "Champions League — Week 5", Competition = "Champions League",
            CompetitionId = Competitions.ChampionsLeague,
        });
        _db.SaveChanges();
        AddFixture("ucl-missed", Now.AddHours(-20), FixtureStatus.PreMatch, "champions-league-week-5");

        Assert.Empty(await MatchWindows.CatchUpAsync(_db, Now));
    }

    [Fact]
    public async Task Backend_windows_include_catch_up()
    {
        AddFixture("missed", Now.AddHours(-20), FixtureStatus.PreMatch);

        var windows = await MatchWindows.ForBackendAsync(_db, Now);

        Assert.True(MatchWindows.Contains(windows, Now));
        Assert.False(MatchWindows.Contains(windows, Now.AddMinutes(30))); // 10:45, between slots
        Assert.True(MatchWindows.Contains(windows, Now.AddHours(2)));     // 12:15
    }
}
