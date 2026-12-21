using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

public record DayCoverage(
    DateOnly Day, double Fraction, List<OutageCause> Causes, bool WholeDayInWindow = true)
{
    /// <summary>
    /// Usable as one point in a daily series.
    ///
    /// Two conditions, and they are not the same question. <see cref="Fraction"/>
    /// asks how much of this day's time inside the window was measured — that is
    /// the honest coverage figure, and a window that starts at noon is not
    /// half-missing, it is half as long. <see cref="WholeDayInWindow"/> asks
    /// whether the day is wholly inside the window at all, because a daily total
    /// for six hours of a day is not comparable with one for twenty-four and
    /// would enter a t-test as a collapse in traffic. A window cut at an
    /// arbitrary instant — which is every window the change watch uses — has such
    /// a day at each end.
    /// </summary>
    public bool Usable => WholeDayInWindow && Fraction >= Coverage.MinUsableDay;
    public bool Total => WholeDayInWindow && Fraction >= 0.9999;
    public double MinutesLost => (1.0 - Fraction) * 24 * 60;
}

/// <summary>Row shape for the per-day bucket count. Not stored.</summary>
public record DayBuckets(string Day, int Slots);

public record WindowCoverage(
    DateTime FromUtc,
    DateTime ToUtc,
    double Fraction,
    int DaysInWindow,
    int DaysUsable,
    List<DayCoverage> Days,
    List<DataOutage> Outages)
{
    public int DaysDropped => DaysInWindow - DaysUsable;
    public bool Complete => DaysDropped == 0;
    public List<DayCoverage> Dropped => Days.Where(d => !d.Usable).ToList();
}

/// <summary>
/// How much of a window the site was actually measuring.
///
/// Every number this product has produced so far assumed the answer was "all of
/// it". A daily total is <c>SUM(Count) GROUP BY day</c>, which gives a day with
/// forty buckets and a day with ninety-six the same standing and the same vote in
/// a t-test. A site that lost an afternoon reports a real-looking daily total
/// that is simply too small, and the shortfall is indistinguishable from traffic
/// going away.
///
/// That is worse than an uncertain number. It is a number wrong in a known
/// direction, and it corrupts the comparisons built on top of it: a before/after
/// study whose after-window lost three days reads as a fall in traffic, and the
/// change watch would then raise it, with a p-value, as a real change. The
/// statistics do not protect against this — they amplify it, because a confident
/// method applied to a biased input returns a confident wrong answer.
///
/// A partial day is therefore DROPPED, never scaled up. Scaling assumes the
/// missing hours resemble the hours that are present, and they do not: outages
/// cluster in weather and at night, which are the hours least like the rest.
/// Dropping costs sample size, which the intervals already show honestly.
/// </summary>
public class Coverage(IDbContextFactory<GatevioDb> dbFactory)
{
    /// <summary>
    /// How much of a day must be measured for its total to be usable.
    ///
    /// A convention, and stated as one. Traffic volume is concentrated enough
    /// that even a day missing 5% can understate by more if the gap lands on a
    /// peak, so this threshold bounds the damage rather than eliminating it. The
    /// product reports the shortfall either way, so a reader can judge.
    /// </summary>
    public const double MinUsableDay = 0.95;

    public const int BucketsPerDay = 96;

    public async Task<WindowCoverage> ForWindowAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var outages = await db.DataOutages.AsNoTracking()
            .Where(o => o.SiteId == siteId
                     && o.FromUtc < toUtc
                     && (o.ToUtc == null || o.ToUtc > fromUtc))
            .OrderBy(o => o.FromUtc)
            .ToListAsync();

        // Coverage is counted from the intervals that are actually stored, not
        // inferred from the outage log. An outage nobody recorded still leaves a
        // hole in the data, and the log is written by people. The log is kept for
        // the other half of the job — saying *why* a day is short — which the
        // data alone cannot answer.
        // Grouped in the database, with the same local-day expression the daily
        // series uses. Computing the day key a second way in C# is how the filter
        // and the thing it filters end up disagreeing about which day is which.
        var counted = await db.Database
            .SqlQueryRaw<DayBuckets>(
                "SELECT date(BucketStartUtc, '-8 hours') AS Day, "
              + "COUNT(DISTINCT BucketStartUtc) AS Slots FROM CountBuckets "
              + "WHERE SiteId = {0} AND BucketStartUtc >= {1} AND BucketStartUtc < {2} "
              + "GROUP BY Day",
                siteId, fromUtc, toUtc)
            .ToListAsync();

        var byDay = counted
            .Where(r => DateOnly.TryParse(r.Day, out _))
            .ToDictionary(r => DateOnly.Parse(r.Day), r => r.Slots);

        var days = new List<DayCoverage>();

        // Walk LOCAL days. The old loop stepped 24 hours from whatever instant the
        // window began, so each slice straddled two local days and its label
        // matched neither the series it was filtering nor the day a reader means.
        var firstDay = DateOnly.FromDateTime(SiteClock.ToLocal(fromUtc));
        var lastDay = DateOnly.FromDateTime(SiteClock.ToLocal(toUtc.AddTicks(-1)));

        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            var dayStart = SiteClock.ToUtc(day.ToDateTime(TimeOnly.MinValue));
            var dayEnd = dayStart.AddDays(1);

            var from = dayStart > fromUtc ? dayStart : fromUtc;
            var to = dayEnd < toUtc ? dayEnd : toUtc;
            if (to <= from) continue;

            var slots = (to - from).TotalMinutes / 15.0;
            byDay.TryGetValue(day, out var measured);

            var causes = new List<OutageCause>();
            foreach (var o in outages)
            {
                var start = o.FromUtc > from ? o.FromUtc : from;
                var end = (o.ToUtc ?? toUtc) < to ? (o.ToUtc ?? toUtc) : to;
                if ((end - start).TotalMinutes > 0 && !causes.Contains(o.Cause))
                    causes.Add(o.Cause);
            }

            days.Add(new DayCoverage(
                day,
                slots <= 0 ? 0 : Math.Clamp(measured / slots, 0, 1),
                causes,
                WholeDayInWindow: from == dayStart && to == dayEnd));
        }

        var fractionOverall = days.Count == 0 ? 1.0 : days.Average(d => d.Fraction);

        return new WindowCoverage(
            fromUtc, toUtc, fractionOverall,
            days.Count, days.Count(d => d.Usable), days, outages);
    }

    /// <summary>
    /// Local days in the window whose coverage falls below the threshold, as a set
    /// the series builders filter against.
    /// </summary>
    public async Task<HashSet<string>> UnusableDaysAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        var cov = await ForWindowAsync(siteId, fromUtc, toUtc);
        return cov.Days.Where(d => !d.Usable)
            .Select(d => d.Day.ToString("yyyy-MM-dd"))
            .ToHashSet();
    }

    /// <summary>
    /// Measured minutes in a window, for reporting how much of it was real.
    ///
    /// Worth being exact about what this does and does not fix. The conflict rate
    /// divides conflicts by counted road users, not by elapsed time, so an outage
    /// shrinks numerator and denominator together and the rate is largely
    /// self-correcting. What is not self-correcting is the conflict COUNT beside
    /// it — a site down a fifth of the window shows about a fifth fewer — and the
    /// projection of how long until a site can be separated from the network,
    /// which assumes the weeks ahead are fully measured and will run short if the
    /// site keeps losing time.
    /// </summary>
    public async Task<double> MeasuredMinutesAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        var cov = await ForWindowAsync(siteId, fromUtc, toUtc);
        return (toUtc - fromUtc).TotalMinutes * cov.Fraction;
    }

    /// <summary>Open outages across a customer's estate, newest first.</summary>
    public async Task<List<DataOutage>> CurrentAsync(int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var q = db.DataOutages.AsNoTracking().Include(o => o.Site).AsQueryable();
        if (customerId is int cid) q = q.Where(o => o.Site!.CustomerId == cid);

        return await q.Where(o => o.ToUtc == null).OrderByDescending(o => o.FromUtc).ToListAsync();
    }

    public static string Describe(OutageCause c) => c switch
    {
        OutageCause.PowerLoss => "Power loss",
        OutageCause.NetworkLoss => "Network loss",
        OutageCause.CameraFault => "Camera fault",
        OutageCause.Obstruction => "Lens obstructed",
        OutageCause.Maintenance => "Maintenance",
        _ => c.ToString()
    };
}
