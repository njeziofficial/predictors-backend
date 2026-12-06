using Microsoft.EntityFrameworkCore;
using OctopusPrediction.Api.Data;
using OctopusPrediction.Api.Entities;

namespace OctopusPrediction.Api.Services;

public record TimeWindow(DateTime Start, DateTime End);

// When the backend has work to do on its own: matches to follow and reminders to send. The
// Cloudflare Worker's "match windows" mode keeps the backend awake only during these (Render's
// free tier otherwise sleeps it), and the live scraper polls fast only during the match ones.
public static class MatchWindows
{
    // Awake before kickoff so the scraper is running (and Chrome launched) when the match starts.
    public static readonly TimeSpan BeforeKickoff = TimeSpan.FromMinutes(30);
    // A match normally ends ~2h after kickoff; the window closes as soon as the scraper sees it
    // end, so this is only the limit for one it hasn't.
    public static readonly TimeSpan AfterKickoff = TimeSpan.FromHours(3);
    // A match still showing live after AfterKickoff keeps the window open (extra time, delays),
    // but never past this, so a fixture stuck "live" can't keep the backend awake for good.
    public static readonly TimeSpan MaxLiveAfterKickoff = TimeSpan.FromHours(6);
    private static readonly TimeSpan LiveGrace = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Lookahead = TimeSpan.FromDays(21);

    // A match whose window closed without the scraper seeing it end (the backend asleep at full
    // time, Render's edge refusing the Worker's pings, every source down) would otherwise never be
    // looked at again, and its predictions never scored. Instead the backend is woken for
    // CatchUpLength every CatchUpEvery, for CatchUpLookback after kickoff: each wake is a fresh
    // start, so the scraper polls every competition at once. Short, spaced windows rather than
    // staying awake: a fixture no source will ever report as finished can't use up Render's free
    // hours or make the scraper poll at full speed (its own schedule, ForMatchesAsync, ignores these).
    public static readonly TimeSpan CatchUpLookback = TimeSpan.FromDays(3);
    public static readonly TimeSpan CatchUpEvery = TimeSpan.FromHours(2);
    public static readonly TimeSpan CatchUpLength = TimeSpan.FromMinutes(30);

    // Upcoming and current match windows, merged where they overlap, in order: every
    // competition's (to keep the backend awake), or one's (the scraper's schedule for it).
    // Competitions switched off don't count: nobody is predicting them.
    public static async Task<IReadOnlyList<TimeWindow>> ForMatchesAsync(
        AppDbContext db, DateTime now, CancellationToken ct = default, string? competitionId = null)
    {
        var disabled = await Competitions.DisabledIdsAsync(db, ct);
        var fixtures = await db.Fixtures.AsNoTracking()
            .Where(f => !disabled.Contains(f.Week.CompetitionId))
            .Where(f => competitionId == null || f.Week.CompetitionId == competitionId)
            .Where(f => f.Status == FixtureStatus.PreMatch || f.Status == FixtureStatus.Live || f.Status == FixtureStatus.HalfTime)
            .Where(f => f.Kickoff > now - MaxLiveAfterKickoff && f.Kickoff < now + Lookahead)
            .Select(f => new { f.Kickoff, f.Status })
            .ToListAsync(ct);

        var windows = fixtures.Select(f =>
        {
            var end = f.Kickoff + AfterKickoff;
            if (f.Status != FixtureStatus.PreMatch && end < now + LiveGrace) end = now + LiveGrace;
            return new TimeWindow(f.Kickoff - BeforeKickoff, end);
        });
        return Merge(windows.Where(w => w.End > now));
    }

    // Match windows plus a short window for each prediction reminder still to send
    // (ReminderBackgroundService sends one PollInterval-ish after its time comes).
    public static async Task<IReadOnlyList<TimeWindow>> ForBackendAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var windows = new List<TimeWindow>(await ForMatchesAsync(db, now, ct));
        windows.AddRange(await CatchUpAsync(db, now, ct));

        var settings = await db.ScraperSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (settings?.ReminderEnabled == true)
        {
            var hours = ReminderSchedule.ParseHours(settings.ReminderOffsetsHours);
            var disabled = await Competitions.DisabledIdsAsync(db, ct);
            var weeks = await db.MatchWeeks.AsNoTracking()
                .Where(w => !disabled.Contains(w.CompetitionId) && w.Fixtures.Any(f => f.Status == FixtureStatus.PreMatch && f.Kickoff > now))
                .Select(w => new
                {
                    w.ReminderSentAt,
                    // As ReminderSchedule.FirstKickoff, in SQL.
                    FirstKickoff = w.Fixtures
                        .Where(f => f.Status != FixtureStatus.Postponed && f.Status != FixtureStatus.Cancelled)
                        .Min(f => (DateTime?)f.Kickoff),
                })
                .ToListAsync(ct);
            foreach (var week in weeks)
            {
                if (week.FirstKickoff is not { } kickoff || kickoff <= now) continue;
                foreach (var sendAt in ReminderSchedule.PendingTimes(kickoff, week.ReminderSentAt, hours))
                    if (sendAt + TimeSpan.FromMinutes(20) > now && sendAt < now + Lookahead)
                        windows.Add(new TimeWindow(sendAt - TimeSpan.FromMinutes(5), sendAt + TimeSpan.FromMinutes(20)));
            }
        }

        return Merge(windows);
    }

    // Catch-up windows (see CatchUpLookback) for matches past their own window but with no result:
    // one CatchUpLength window at each multiple of CatchUpEvery (UTC), from the current one until
    // the last such match is CatchUpLookback past kickoff. Fixed slots, so the Worker's cached
    // copy of the schedule stays right between refreshes.
    public static async Task<IReadOnlyList<TimeWindow>> CatchUpAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        var disabled = await Competitions.DisabledIdsAsync(db, ct);
        var preMatchOver = now - AfterKickoff;
        var liveOver = now - MaxLiveAfterKickoff;
        var stale = await db.Fixtures.AsNoTracking()
            .Where(f => !disabled.Contains(f.Week.CompetitionId))
            .Where(f => f.Kickoff > now - CatchUpLookback)
            // Past the window ForMatchesAsync gives it: a match not seen to start is given up on
            // AfterKickoff after kickoff, one still live MaxLiveAfterKickoff after.
            // Or one marked over with no score (FixtureSync no longer does that, but an older
            // reading or an edit may have): it has no window of its own at all.
            .Where(f => (f.Status == FixtureStatus.PreMatch && f.Kickoff <= preMatchOver)
                || ((f.Status == FixtureStatus.Live || f.Status == FixtureStatus.HalfTime) && f.Kickoff <= liveOver)
                || (f.Status == FixtureStatus.Ended && (f.FinalScoreHome == null || f.FinalScoreAway == null)))
            .Select(f => (DateTime?)f.Kickoff)
            .MaxAsync(ct);
        if (stale is not { } latest) return [];

        var until = latest + CatchUpLookback;
        var start = new DateTime(now.Ticks - now.Ticks % CatchUpEvery.Ticks, DateTimeKind.Utc);
        var windows = new List<TimeWindow>();
        for (; start < until; start += CatchUpEvery)
        {
            var end = start + CatchUpLength;
            if (end > now) windows.Add(new TimeWindow(start, end));
        }
        return windows;
    }

    public static bool Contains(IEnumerable<TimeWindow> windows, DateTime at) =>
        windows.Any(w => w.Start <= at && at < w.End);

    private static List<TimeWindow> Merge(IEnumerable<TimeWindow> windows)
    {
        var merged = new List<TimeWindow>();
        foreach (var w in windows.OrderBy(w => w.Start))
        {
            if (merged.Count > 0 && w.Start <= merged[^1].End)
                merged[^1] = merged[^1] with { End = w.End > merged[^1].End ? w.End : merged[^1].End };
            else
                merged.Add(w);
        }
        return merged;
    }
}
