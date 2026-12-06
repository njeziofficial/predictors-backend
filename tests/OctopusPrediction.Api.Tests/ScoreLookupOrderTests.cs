using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.Scraping;
using PuppeteerSharp;

namespace OctopusPrediction.Api.Tests;

// Where the scraper looks for a score the poll's source left out of a finished match.
public class ScoreLookupOrderTests
{
    private sealed class Source(string name) : IMatchSource
    {
        public string Name => name;
        public bool ProvidesRounds => false;
        public Task<ScrapedMatchDto[]> ScrapeAsync(IPage page, CancellationToken ct) => Task.FromResult<ScrapedMatchDto[]>([]);
    }

    private static readonly Source Flashscore = new("Flashscore"), FotMob = new("FotMob"), Bbc = new("BBC Sport"), Espn = new("ESPN");
    private static readonly IMatchSource[] Registered = [Flashscore, FotMob, Bbc, Espn];

    [Fact]
    public void Single_mode_still_asks_the_other_registered_sources()
    {
        // Single mode: the plan is just the source that left the score out.
        var order = SourcePlan.ScoreLookupOrder([Flashscore], Registered, Flashscore);

        Assert.Equal(["FotMob", "BBC Sport", "ESPN"], order.Select(s => s.Name));
    }

    [Fact]
    public void The_rest_of_the_plan_comes_first_then_the_others()
    {
        var order = SourcePlan.ScoreLookupOrder([Bbc, Flashscore, Espn], Registered, Flashscore);

        Assert.Equal(["ESPN", "FotMob"], order.Select(s => s.Name));
    }
}
