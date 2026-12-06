using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.LiveScores;
using PuppeteerSharp;

namespace OctopusPrediction.Api.Services.Scraping;

/// <summary>
/// Goal.com's fixtures-and-results page for one competition. It's built server-side and carries
/// its data as JSON in the page (__NEXT_DATA__): the current game week ("Game Week 15") and its
/// matches, each with a status ("FIXTURE", "LIVE", "RESULT"), the period and minute while live
/// ({"type":"HALF_TIME","minute":45,"extra":2}), the score and the kickoff in UTC. That JSON is
/// read, not the markup. With the game week it can create fixtures as well as score them.
///
/// The configured URL is the competition's page ("…/competition/laliga/fixtures-results/34pl…");
/// another competition is another URL (appsettings.json). Added 06/12/2026 to replace FotMob.
/// </summary>
internal sealed partial class GoalSource(ILogger<GoalSource> logger, IOptions<LiveScraperSettings> options) : IMatchSource
{
    public string Name => "Goal";
    public bool ProvidesRounds => true;

    private const string DefaultUrl = "https://www.goal.com/en/competition/laliga/fixtures-results/34pl8szyvrbwcmfkuocjm3r6t";
    private readonly string _url = options.Value.Sources.GetValueOrDefault("Goal", DefaultUrl);

    public async Task<ScrapedMatchDto[]> ScrapeAsync(IPage page, CancellationToken ct)
    {
        var response = await page.GoToAsync(_url, new NavigationOptions
        {
            WaitUntil = [WaitUntilNavigation.DOMContentLoaded],
            Timeout = 30_000
        });
        if (response is null || !response.Ok)
        {
            logger.LogWarning("[Goal] {Url} answered {Status}", _url, response is null ? "nothing" : (int)response.Status);
            return [];
        }
        var matches = Parse(await response.TextAsync());
        if (matches.Length == 0)
            logger.LogWarning("[Goal] No matches in {Url} — the page's embedded data may have changed", _url);
        return matches;
    }

    /// <summary>The matches in the page's embedded data: every game week that lists any.</summary>
    internal static ScrapedMatchDto[] Parse(string html)
    {
        var data = NextData().Match(html);
        if (!data.Success) return [];
        using var doc = JsonDocument.Parse(data.Groups[1].Value);
        if (!doc.RootElement.TryGetProperty("props", out var props) || !props.TryGetProperty("pageProps", out var pp)
            || !pp.TryGetProperty("content", out var content) || !content.TryGetProperty("gamesets", out var gamesets)
            || gamesets.ValueKind != JsonValueKind.Array)
            return [];

        var matches = new List<ScrapedMatchDto>();
        foreach (var set in gamesets.EnumerateArray())
        {
            if (!set.TryGetProperty("matches", out var list) || list.ValueKind != JsonValueKind.Array) continue;
            var round = Round(Text(set, "name"));
            foreach (var e in list.EnumerateArray())
            {
                var home = e.TryGetProperty("teamA", out var a) ? Text(a, "name") : null;
                var away = e.TryGetProperty("teamB", out var b) ? Text(b, "name") : null;
                if (Text(e, "id") is not { } id || home is null || away is null) continue;
                var m = new ScrapedMatchDto
                {
                    Id = $"goal-{id}",
                    Home = home,
                    Away = away,
                    Time = Kickoff(Text(e, "startDate")),
                    Round = round,
                };
                e.TryGetProperty("score", out var score);
                e.TryGetProperty("period", out var period);
                var penalties = e.TryGetProperty("penalty", out var pen) && pen.ValueKind == JsonValueKind.Object;
                Apply(m, Text(e, "status"), Text(period, "type"), Text(period, "minute"), Text(period, "extra"),
                    Text(score, "teamA"), Text(score, "teamB"), penalties);
                matches.Add(m);
            }
        }
        return [.. matches];
    }

    /// <summary>
    /// Goal's status as the readings every source gives. A called-off match ("POSTPONED",
    /// "CANCELLED", "SUSPENDED", "ABANDONED") goes on as its words, with no flags (MatchReading.CalledOff).
    /// </summary>
    internal static void Apply(ScrapedMatchDto m, string? status, string? periodType, string? minute, string? extra,
        string? scoreHome, string? scoreAway, bool penalties)
    {
        if (MatchReading.CalledOff(status) is not null)
        {
            (m.Stage, m.ScoreHome, m.ScoreAway) = (status, scoreHome, scoreAway);
            return;
        }

        switch (status)
        {
            case "FIXTURE":
                (m.IsScheduled, m.IsLive) = (true, false);
                break;
            case "LIVE":
                (m.IsScheduled, m.IsLive, m.ScoreHome, m.ScoreAway) = (false, true, scoreHome, scoreAway);
                m.Stage = Stage(periodType, minute, extra);
                break;
            case "RESULT":
                (m.IsScheduled, m.IsLive, m.ScoreHome, m.ScoreAway) = (false, false, scoreHome, scoreAway);
                // A knockout match settled on penalties (see MatchReading.IsExtraTime).
                m.Stage = penalties ? "Pen" : null;
                break;
            default:
                // A status not seen yet reads as not started: nothing is scored on it.
                m.Stage = status;
                break;
        }
    }

    // "HT" at half time; "ET"/"Pen" in extra time or a shoot-out without a minute; else the
    // minute as the other sources write it ("67'", "45+2'").
    private static string? Stage(string? periodType, string? minute, string? extra)
    {
        var type = periodType?.ToUpperInvariant() ?? "";
        if (type.Contains("HALF_TIME") || type == "HALFTIME") return "HT";
        if (type.Contains("PENALT") || type.Contains("SHOOT")) return "Pen";
        if (string.IsNullOrEmpty(minute) || minute == "0") return type.Contains("EXTRA") ? "ET" : null;
        return extra is null or "0" ? $"{minute}'" : $"{minute}+{extra}'";
    }

    // "Game Week 15" → "Round 15", as the other sources name a league round. Any other name
    // (a knockout round) is passed on for CompetitionRounds to read.
    private static string? Round(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var week = GameWeek().Match(name);
        return week.Success ? $"Round {week.Groups[1].Value}" : name.Trim();
    }

    // Goal gives "2026-12-06T15:15:00.000Z"; the readings use whole-second ISO UTC.
    private static string? Kickoff(string? date) =>
        DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc)
            ? utc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : null;

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    [GeneratedRegex(@"<script id=""__NEXT_DATA__""[^>]*>(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex NextData();

    [GeneratedRegex(@"^\s*game\s*week\s*(\d+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GameWeek();
}
