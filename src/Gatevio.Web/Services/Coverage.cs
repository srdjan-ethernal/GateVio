using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

public record DayCoverage(DateOnly Day, double Fraction, List<OutageCause> Causes)
{
    public bool Usable => Fraction >= Coverage.MinUsableDay;
    public bool Total => Fraction >= 0.9999;
    public double MinutesLost => (1.0 - Fraction) * 24 * 60;
}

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

        var days = new List<DayCoverage>();

        for (var t = fromUtc; t < toUtc; t = t.AddDays(1))
        {
            var dayFrom = t;
            var dayTo = t.AddDays(1) > toUtc ? toUtc : t.AddDays(1);
            var span = (dayTo - dayFrom).TotalMinutes;
            if (span <= 0) continue;

            double lost = 0;
            var causes = new List<OutageCause>();

            foreach (var o in outages)
            {
                var start = o.FromUtc > dayFrom ? o.FromUtc : dayFrom;
                var end = (o.ToUtc ?? toUtc) < dayTo ? (o.ToUtc ?? toUtc) : dayTo;
                var overlap = (end - start).TotalMinutes;
                if (overlap <= 0) continue;

                lost += overlap;
                if (!causes.Contains(o.Cause)) causes.Add(o.Cause);
            }

            var fraction = Math.Clamp(1.0 - lost / span, 0, 1);
            days.Add(new DayCoverage(
                DateOnly.FromDateTime(SiteClock.ToLocal(dayFrom)), fraction, causes));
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
