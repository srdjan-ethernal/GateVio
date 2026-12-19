using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

public enum AadtStanding
{
    /// <summary>A full year of valid months. The figure is an annual average.</summary>
    Publishable,
    /// <summary>A year of record, but months inside it fall short on valid days.</summary>
    MonthsIncomplete,
    /// <summary>Less than a year of measurement, whatever the commissioning date says.</summary>
    TooShort
}

public record MonthRecord(int Year, int Month, int DaysInMonth, int DaysUsable, bool WhollyInRecord)
{
    /// <summary>
    /// Whether the month can be judged at all.
    ///
    /// The first and last months of a record are nearly always partial — the site
    /// went live mid-November, and this December is still in progress. Counting
    /// those against the site would make a 401-day record fail for two months it
    /// was never asked to cover, which is what the first version of this did.
    /// Their days still feed the mean; they simply are not evidence of a gap.
    /// </summary>
    public bool Assessable => WhollyInRecord;

    public bool Valid => !Assessable || DaysUsable >= AnnualAverage.MinValidDaysPerMonth;

    public string Label => new DateTime(Year, Month, 1).ToString("MMM yyyy");
}

public record SiteAadt(
    Site Site,
    AadtStanding Standing,
    int DaysOfRecord,
    int DaysUsable,
    DateOnly? FirstDay,
    DateOnly? LastDay,
    List<MonthRecord> Months,
    double? Aadt,
    double? MeasurementBandPct,
    double InterimMean,
    DateOnly? EarliestPublishable)
{
    public int MonthsAssessable => Months.Count(m => m.Assessable);
    public int MonthsValid => Months.Count(m => m.Assessable && m.Valid);
    public List<MonthRecord> MonthsShort => Months.Where(m => m.Assessable && !m.Valid).ToList();

    /// <summary>
    /// Months since the site was commissioned, which is what a brochure would
    /// quote. Kept beside <see cref="DaysOfRecord"/> precisely so the two can be
    /// seen to disagree.
    /// </summary>
    public int MonthsSinceCommissioned { get; init; }

    /// <summary>The 365 days the annual figure was taken over, when there is one.</summary>
    public DateOnly? AnnualFrom { get; init; }
    public DateOnly? AnnualTo { get; init; }
    public int AnnualDays { get; init; }

    public bool RecordContradictsCommissioning =>
        MonthsSinceCommissioned >= 12 && DaysOfRecord < 365;
}

/// <summary>
/// Annual average daily traffic, and when this product will not produce one.
///
/// AADT is the number every highway agency asks for: it goes on the submission,
/// the impact study and the grant application. It is also the number the counting
/// industry is loosest with, because the usual product is a two-week count
/// multiplied by day-of-week and seasonal factors borrowed from somewhere else.
/// The factoring carries error that almost nobody reports, and the result is
/// quoted to four significant figures regardless.
///
/// A continuous sensor can avoid the whole problem — but only by actually having
/// run for a year. Until then there is no honest AADT here, and no amount of
/// arithmetic creates one:
///
///  * Factoring a short count needs factors from a continuous station in the same
///    factor group, and establishing that two roads behave alike needs a year of
///    data at the reference station. We do not have one. Borrowing a published
///    factor set from another jurisdiction would import that jurisdiction's
///    seasonality along with its number.
///  * Extrapolating six weeks to a year assumes the missing forty-six are like
///    the six, which is the assumption AADT exists to avoid.
///
/// So this reports the real figure where a year of valid months exists, and
/// otherwise says what is there, what is missing, and the date the answer
/// arrives. Eligibility is decided by rows on disk, never by the commissioning
/// date — a site can have been installed for thirteen months and hold six weeks
/// of data, and that case is in front of us.
///
/// One consequence worth stating plainly, because it is the argument for
/// measuring continuously at all: a full year of daily totals is a census of the
/// year, not a sample of it. There is no sampling error to report — the mean is
/// the average. What remains is measurement error, which is the detector's
/// validated band. A short count has both and usually reports neither.
/// </summary>
public class AnnualAverage(
    string connectionString, IDbContextFactory<GatevioDb> dbFactory,
    Coverage coverage, AccuracyService accuracy)
{
    /// <summary>
    /// Usable days a month needs before it counts toward a year.
    ///
    /// This product's own convention, not a citation. Agencies set their own
    /// thresholds and some require per-day-of-week minimums as well; a submission
    /// should be checked against the receiving agency's rule rather than this
    /// one. Stated here so a reader can see what it is and disagree with it.
    /// </summary>
    public const int MinValidDaysPerMonth = 20;

    public const int DaysForAYear = 365;

    public async Task<List<SiteAadt>> GetAsync(int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var sites = await db.Sites.AsNoTracking()
            .Where(s => s.IsActive && (customerId == null || s.CustomerId == customerId))
            .OrderBy(s => s.Name)
            .ToListAsync();

        var result = new List<SiteAadt>();
        foreach (var site in sites) result.Add(await ForSiteAsync(site));
        return result;
    }

    public async Task<SiteAadt> ForSiteAsync(Site site)
    {
        var daily = await DailyTotalsAsync(site.Id);

        var now = DateTime.UtcNow;
        int monthsSince = (int)Math.Floor((now - site.CommissionedOn).TotalDays / 30.44);

        if (daily.Count == 0)
        {
            return new SiteAadt(site, AadtStanding.TooShort, 0, 0, null, null, [],
                null, null, 0, null) { MonthsSinceCommissioned = monthsSince };
        }

        var first = daily.Keys.Min();
        var last = daily.Keys.Max();
        int span = last.DayNumber - first.DayNumber + 1;

        // Days the site measured well enough to contribute a daily total. The
        // same threshold the studies use, for the same reason.
        var unusable = await coverage.UnusableDaysAsync(
            site.Id,
            SiteClock.ToUtc(first.ToDateTime(TimeOnly.MinValue)),
            SiteClock.ToUtc(last.AddDays(1).ToDateTime(TimeOnly.MinValue)));

        var usable = daily
            .Where(kv => !unusable.Contains(kv.Key.ToString("yyyy-MM-dd")))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var months = usable
            .GroupBy(kv => (kv.Key.Year, kv.Key.Month))
            .Select(g =>
            {
                var monthStart = new DateOnly(g.Key.Year, g.Key.Month, 1);
                var monthEnd = monthStart.AddMonths(1).AddDays(-1);
                return new MonthRecord(
                    g.Key.Year, g.Key.Month,
                    DateTime.DaysInMonth(g.Key.Year, g.Key.Month),
                    g.Count(),
                    WhollyInRecord: monthStart >= first && monthEnd <= last);
            })
            .OrderBy(m => m.Year).ThenBy(m => m.Month)
            .ToList();

        // A record longer than a year is not averaged whole. Thirteen months of
        // daily totals give November and December two votes each, so the mean
        // carries whatever those months do — and for traffic they do plenty. The
        // annual figure is taken over the most recent 365 days of the record, and
        // the page says which days those were.
        var yearFrom = last.AddDays(-(DaysForAYear - 1));
        var inYear = usable.Where(kv => kv.Key >= yearFrom).ToDictionary(kv => kv.Key, kv => kv.Value);

        double interim = usable.Count > 0 ? usable.Values.Average() : 0;
        double annual = inYear.Count > 0 ? inYear.Values.Average() : interim;

        // The earliest a year can be completed, assuming nothing more is lost.
        // Stated as the optimistic date on purpose: it is a floor, not a promise.
        var earliest = first.AddDays(DaysForAYear - 1);

        var standing =
            span < DaysForAYear ? AadtStanding.TooShort
          : months.Any(m => m.Assessable && !m.Valid) ? AadtStanding.MonthsIncomplete
          : AadtStanding.Publishable;

        double? aadt = standing == AadtStanding.Publishable ? Math.Round(annual, 0) : null;

        // Measurement error, not sampling error — see the note on this class. The
        // figure is an all-class total, so the band has to be the volume-weighted
        // one across the classes, not the car band standing in for the lot.
        double? band = null;
        if (aadt is not null)
        {
            var acc = await accuracy.GetSiteAccuracyAsync(site.Id);
            var mix = await ClassMixAsync(site.Id, yearFrom, last);
            band = AccuracyService.WeightedBand(acc, mix) * 100;
        }

        return new SiteAadt(
            site, standing, span, usable.Count, first, last, months,
            aadt, band is double b ? Math.Round(b, 2) : null,
            Math.Round(interim, 0), earliest)
        {
            MonthsSinceCommissioned = monthsSince,
            AnnualFrom = inYear.Count > 0 ? inYear.Keys.Min() : null,
            AnnualTo = inYear.Count > 0 ? inYear.Keys.Max() : null,
            AnnualDays = inYear.Count
        };
    }

    async Task<List<(RoadUserClass Cls, long Count)>> ClassMixAsync(
        int siteId, DateOnly fromDay, DateOnly toDay)
    {
        await using var c = new SqliteConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            "SELECT Class, SUM(\"Count\") FROM CountBuckets " +
            "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t GROUP BY Class";
        cmd.Parameters.AddWithValue("$s", siteId);
        cmd.Parameters.AddWithValue("$f", SiteClock.ToUtc(fromDay.ToDateTime(TimeOnly.MinValue)));
        cmd.Parameters.AddWithValue("$t", SiteClock.ToUtc(toDay.AddDays(1).ToDateTime(TimeOnly.MinValue)));

        var rows = new List<(RoadUserClass, long)>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            if (!r.IsDBNull(1)) rows.Add(((RoadUserClass)r.GetInt32(0), r.GetInt64(1)));

        return rows;
    }

    async Task<Dictionary<DateOnly, double>> DailyTotalsAsync(int siteId)
    {
        await using var c = new SqliteConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            "SELECT date(BucketStartUtc, '-8 hours') AS d, SUM(\"Count\") FROM CountBuckets " +
            "WHERE SiteId = $s GROUP BY d ORDER BY d";
        cmd.Parameters.AddWithValue("$s", siteId);

        var map = new Dictionary<DateOnly, double>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            if (!r.IsDBNull(1) && DateOnly.TryParse(r.GetString(0), out var d))
                map[d] = r.GetDouble(1);

        return map;
    }

    public static string Describe(AadtStanding s) => s switch
    {
        AadtStanding.Publishable => "Annual average",
        AadtStanding.MonthsIncomplete => "Months short of valid days",
        _ => "Less than a year measured"
    };
}
