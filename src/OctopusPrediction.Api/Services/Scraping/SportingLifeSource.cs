using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OctopusPrediction.Api.Services;
using OctopusPrediction.Api.Services.LiveScores;
using PuppeteerSharp;

namespace OctopusPrediction.Api.Services.Scraping;

/// <summary>
/// Sporting Life's fixtures-and-results page for a day ("…/football/fixtures-results/2026-12-06"),
/// every competition's matches as JSON in the page (__NEXT_DATA__): each with its competition
/// (Spanish La Liga is 74, the Champions League 63), a state ("PREMATCH", "FIRSTHALF",
/// "HALFTIME", "SECONDHALF", "FULLTIME"), a clock ("52'", "90+1'", "HT", "FT", "AET"), the score
/// and the kickoff in UTC. It gives no round, so it only scores fixtures another source made.
///
/// The configured URL is the fixtures-results page with the competition's id as "?competition=74";
/// the id picks the matches, and isn't sent to the site. Today's page (UTC) is read, and
/// yesterday's too in the small hours, for a match that ran past midnight. Added 06/12/2026 to
/// replace FotMob.
/// </summary>
internal sealed partial class SportingLifeSource(ILogger<SportingLifeSource> logger, IOptions<LiveScraperSettings> options) : IMatchSource
{
    public string Name => "Sporting Life";
    public bool ProvidesRounds => false;

    private const string DefaultUrl = "https://www.sportinglife.com/football/fixtures-results?competition=74";
    private const int DefaultCompetitionId = 74;
    private static readonly TimeSpan YesterdayUntil = TimeSpan.FromHours(3);

    private readonly string _baseUrl = BaseUrl(options.Value.Sources.GetValueOrDefault("SportingLife", DefaultUrl));
    private readonly int _competitionId = CompetitionId(options.Value.Sources.GetValueOrDefault("SportingLife", DefaultUrl));

    public async Task<ScrapedMatchDto[]> ScrapeAsync(IPage page, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var days = now.TimeOfDay < YesterdayUntil ? new[] { now.Date.AddDays(-1), now.Date } : [now.Date];

        var matches = new Dictionary<string, ScrapedMatchDto>();
        foreach (var day in days)
        {
            var url = $"{_baseUrl}/{day:yyyy-MM-dd}";
            var response = await page.GoToAsync(url, new NavigationOptions
            {
                WaitUntil = [WaitUntilNavigation.DOMContentLoaded],
                Timeout = 30_000
            });
            if (response is null || !response.Ok)
            {
                logger.LogWarning("[Sporting Life] {Url} answered {Status}", url, response is null ? "nothing" : (int)response.Status);
                return [];
            }
            foreach (var m in Parse(await response.TextAsync(), _competitionId)) matches[m.Id!] = m;
        }
        // An empty day is normal (no match of this competition today): nothing to warn about.
        return [.. matches.Values];
    }

    /// <summary>The competition's matches in a day page's embedded data.</summary>
    internal static ScrapedMatchDto[] Parse(string html, int competitionId)
    {
        var data = NextData().Match(html);
        if (!data.Success) return [];
        using var doc = JsonDocument.Parse(data.Groups[1].Value);
        if (!doc.RootElement.TryGetProperty("props", out var props) || !props.TryGetProperty("pageProps", out var pp)
            || !pp.TryGetProperty("matches", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        var wanted = competitionId.ToString(CultureInfo.InvariantCulture);
        var matches = new List<ScrapedMatchDto>();
        foreach (var e in list.EnumerateArray())
        {
            var competition = e.TryGetProperty("competition", out var c) && c.TryGetProperty("competition_reference", out var cr)
                ? Text(cr, "id") : null;
            if (competition != wanted) continue;
            var (home, scoreHome) = Side(e, "team_score_a");
            var (away, scoreAway) = Side(e, "team_score_b");
            var id = e.TryGetProperty("match_reference", out var mr) ? Text(mr, "id") : null;
            if (id is null || home is null || away is null) continue;

            var m = new ScrapedMatchDto
            {
                Id = $"sl-{id}",
                Home = home,
                Away = away,
                Time = Kickoff(Text(e, "match_date")),
            };
            Apply(m, Text(e, "state"), Text(e, "clock"), scoreHome, scoreAway);
            matches.Add(m);
        }
        return [.. matches];
    }

    /// <summary>
    /// Sporting Life's state as the readings every source gives. It shows 0–0 before kickoff, so a
    /// match not started takes no score. A called-off match goes on as its words, with no flags.
    /// </summary>
    internal static void Apply(ScrapedMatchDto m, string? state, string? clock, string? scoreHome, string? scoreAway)
    {
        if (MatchReading.CalledOff(state) is not null)
        {
            (m.Stage, m.ScoreHome, m.ScoreAway) = (state, scoreHome, scoreAway);
            return;
        }

        var s = state?.ToUpperInvariant() ?? "";
        if (s == "PREMATCH")
        {
            (m.IsScheduled, m.IsLive) = (true, false);
        }
        else if (s is "FULLTIME" or "RESULT" or "FINISHED")
        {
            (m.IsScheduled, m.IsLive, m.ScoreHome, m.ScoreAway) = (false, false, scoreHome, scoreAway);
            // A knockout match decided after 90 minutes (see MatchReading.IsExtraTime).
            var c = clock?.ToUpperInvariant() ?? "";
            m.Stage = c.Contains("PEN") ? "Pen" : c == "AET" ? "AET" : null;
        }
        else if (s.Contains("HALF") || s.Contains("EXTRA") || s.Contains("PENALT") || s.Contains("SHOOT"))
        {
            (m.IsScheduled, m.IsLive, m.ScoreHome, m.ScoreAway) = (false, true, scoreHome, scoreAway);
            m.Stage = s == "HALFTIME" ? "HT"
                : s.Contains("PENALT") || s.Contains("SHOOT") ? "Pen"
                : clock is not null && clock.EndsWith('\'') ? clock
                : s.Contains("EXTRA") ? "ET"
                : null;
        }
        else
        {
            // A state not seen yet reads as not started: nothing is scored on it.
            m.Stage = state;
        }
    }

    private static (string? Name, string? Score) Side(JsonElement e, string side)
    {
        if (!e.TryGetProperty(side, out var s)) return (null, null);
        var name = s.TryGetProperty("team", out var team) ? Text(team, "name") : null;
        var score = s.TryGetProperty("score", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
            ? Text(list[0], "score") : null;
        return (name, score);
    }

    /// <summary>The configured URL without its query ("?competition=74"), the day going on the end.</summary>
    internal static string BaseUrl(string configured)
    {
        var q = configured.IndexOfAny(['?', '#']);
        return (q < 0 ? configured : configured[..q]).TrimEnd('/');
    }

    /// <summary>The competition id in the configured URL ("?competition=74"), or La Liga's.</summary>
    internal static int CompetitionId(string? configured) =>
        configured is not null && CompetitionInUrl().Match(configured) is { Success: true } match
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : DefaultCompetitionId;

    // Sporting Life gives "2026-12-06T17:30:00.000Z"; the readings use whole-second ISO UTC.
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

    [GeneratedRegex(@"[?&]competition=(\d+)")]
    private static partial Regex CompetitionInUrl();
}
