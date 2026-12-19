using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>What a study measures. Each one reduces to a daily series per site.</summary>
public enum StudyMetric
{
    AllRoadUsers, MotorVehicles, Cyclists, Pedestrians, AverageSpeed, Conflicts
}

/// <summary>One metric's result for one study.</summary>
public record MetricResult(
    StudyMetric Metric,
    string Unit,
    Sample TreatedBefore, Sample TreatedAfter,
    Sample? ControlBefore, Sample? ControlAfter,
    Estimate? Change,            // treated site, after minus before
    Estimate? Adjusted,          // difference-in-differences, when a control exists
    bool LowerIsBetter)
{
    /// <summary>The estimate a reader should quote: adjusted when there is one.</summary>
    public Estimate? Headline => Adjusted ?? Change;

    public double? PercentChange =>
        TreatedBefore.Mean > 0 && Change is not null
            ? Change.Value.Value / TreatedBefore.Mean
            : null;
}

public record StudyWindows(DateTime BeforeFrom, DateTime BeforeTo, DateTime AfterFrom, DateTime AfterTo);

/// <summary>One day of one metric, as it entered the test.</summary>
public record DailyValue(DateOnly Day, double Value);

/// <summary>
/// How much of each window the sites were actually measuring, kept on the result
/// so the page shows days that exist rather than days that were planned.
/// </summary>
public record StudyCoverage(
    WindowCoverage TreatedBefore,
    WindowCoverage TreatedAfter,
    WindowCoverage? ControlBefore,
    WindowCoverage? ControlAfter)
{
    public int TreatedDropped => TreatedBefore.DaysDropped + TreatedAfter.DaysDropped;
    public int ControlDropped =>
        (ControlBefore?.DaysDropped ?? 0) + (ControlAfter?.DaysDropped ?? 0);
    public bool AnyDropped => TreatedDropped + ControlDropped > 0;

    /// <summary>
    /// Whether the two sides of the comparison are now different lengths. This is
    /// the one that matters: a difference between a 14-day mean and an 11-day
    /// mean is still a difference of means, but the shorter side carries more
    /// week-of-day imbalance, and if the lost days were weekdays the comparison
    /// is tilted rather than merely noisier.
    /// </summary>
    public bool Unbalanced => TreatedBefore.DaysUsable != TreatedAfter.DaysUsable;

    public IEnumerable<DataOutage> TreatedOutages =>
        TreatedBefore.Outages.Concat(TreatedAfter.Outages).DistinctBy(o => o.Id);

    public IEnumerable<DataOutage> ControlOutages =>
        (ControlBefore?.Outages ?? []).Concat(ControlAfter?.Outages ?? []).DistinctBy(o => o.Id);

    public IEnumerable<DataOutage> AllOutages =>
        TreatedOutages.Concat(ControlOutages).DistinctBy(o => o.Id);

    /// <summary>
    /// Causes at one site only. The two sites fail for different reasons and
    /// naming the control's power cut as though the measured site had it would be
    /// a small lie in a document written to be checked.
    /// </summary>
    public static string Causes(IEnumerable<DataOutage> outages) =>
        string.Join(", ", outages
            .Select(o => Services.Coverage.Describe(o.Cause).ToLowerInvariant())
            .Distinct());
}

public record StudyResult(
    Study Study,
    string SiteName,
    string? ControlSiteName,
    StudyWindows Windows,
    List<MetricResult> Metrics,
    List<string> Caveats,
    StudyCoverage Coverage);

/// <summary>
/// Produces before/after evaluations that a sceptic can argue with.
///
/// The market's usual before/after is two totals and a percentage. That number
/// credits the intervention with the season, the weather and everything else
/// that moved in the same weeks, and it never says whether the change is larger
/// than the week-to-week noise it was measured against. This service reports the
/// interval, subtracts an untreated control where one exists, and names what it
/// still cannot account for.
/// </summary>
public class StudyService(
    string connectionString, IDbContextFactory<GatevioDb> dbFactory, Coverage coverage)
{
    const string LocalShift = "'-8 hours'";

    public async Task<List<Study>> GetStudiesAsync(int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Studies.AsNoTracking()
            .Include(s => s.Site).Include(s => s.ControlSite)
            .Where(s => customerId == null || s.Site!.CustomerId == customerId)
            .OrderByDescending(s => s.InterventionUtc)
            .ToListAsync();
    }

    public async Task<StudyResult?> GetResultAsync(int studyId, int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        // The customer filter sits inside the query, so another customer's study
        // is "not found" rather than refused — the same rule as sites.
        var study = await db.Studies.AsNoTracking()
            .Include(s => s.Site).Include(s => s.ControlSite)
            .Where(s => customerId == null || s.Site!.CustomerId == customerId)
            .FirstOrDefaultAsync(s => s.Id == studyId);

        if (study is null) return null;
        return await BuildAsync(study);
    }

    public async Task<StudyResult> BuildAsync(Study study)
    {
        var w = Windows(study);
        var metrics = new List<MetricResult>();

        foreach (var m in Enum.GetValues<StudyMetric>())
        {
            var tb = Sample.From(await SeriesAsync(study.SiteId, m, w.BeforeFrom, w.BeforeTo));
            var ta = Sample.From(await SeriesAsync(study.SiteId, m, w.AfterFrom, w.AfterTo));

            Sample? cb = null, ca = null;
            if (study.ControlSiteId is int c)
            {
                cb = Sample.From(await SeriesAsync(c, m, w.BeforeFrom, w.BeforeTo));
                ca = Sample.From(await SeriesAsync(c, m, w.AfterFrom, w.AfterTo));
            }

            var change = Stats.Difference(ta, tb);
            Estimate? adjusted = cb is Sample cbv && ca is Sample cav
                ? Stats.DifferenceInDifferences(ta, tb, cav, cbv)
                : null;

            metrics.Add(new MetricResult(
                m, Unit(m), tb, ta, cb, ca, change, adjusted, LowerIsBetter(m)));
        }

        var cov = new StudyCoverage(
            await coverage.ForWindowAsync(study.SiteId, w.BeforeFrom, w.BeforeTo),
            await coverage.ForWindowAsync(study.SiteId, w.AfterFrom, w.AfterTo),
            study.ControlSiteId is int cs
                ? await coverage.ForWindowAsync(cs, w.BeforeFrom, w.BeforeTo) : null,
            study.ControlSiteId is int cs2
                ? await coverage.ForWindowAsync(cs2, w.AfterFrom, w.AfterTo) : null);

        return new StudyResult(
            study, study.Site?.Name ?? "", study.ControlSite?.Name,
            w, metrics, Caveats(study, metrics, cov), cov);
    }

    /// <summary>
    /// The two windows, equal in length, separated by the washout on both sides
    /// of the intervention.
    ///
    /// Both are aligned to local midnight at the site. A window that starts
    /// mid-afternoon would make its first and last days partial, and a partial
    /// day entering a daily series as though it were a whole one is an outlier
    /// that inflates the variance and buries whatever effect is there.
    /// </summary>
    public static StudyWindows Windows(Study s)
    {
        var day = SiteClock.ToLocal(s.InterventionUtc).Date;

        var afterFrom = day.AddDays(s.WashoutDays);
        var afterTo = afterFrom.AddDays(s.WindowDays);
        var beforeTo = day.AddDays(-s.WashoutDays);
        var beforeFrom = beforeTo.AddDays(-s.WindowDays);

        return new StudyWindows(
            SiteClock.ToUtc(beforeFrom), SiteClock.ToUtc(beforeTo),
            SiteClock.ToUtc(afterFrom), SiteClock.ToUtc(afterTo));
    }

    /// <summary>
    /// What this study cannot account for, stated on the study rather than in a
    /// footnote. Each entry is a reason a reader might be right to doubt the result.
    /// </summary>
    static List<string> Caveats(Study s, List<MetricResult> metrics, StudyCoverage cov)
    {
        var list = new List<string>();

        // First, because it changes what every other number here means. The days
        // are gone from the series, not scaled back up — so the estimates are
        // computed from real days only, and the cost is sample size rather than
        // a silent bias.
        if (cov.TreatedDropped > 0)
        {
            list.Add(
                $"{cov.TreatedDropped} day(s) dropped from the measured site's windows because "
              + $"it was not reporting for enough of them ({StudyCoverage.Causes(cov.TreatedOutages)}). "
              + "They are excluded, not estimated: scaling a partial day up assumes the missing "
              + "hours look like the hours that are present, and outages cluster at night and "
              + "in bad weather, which are the hours least like the rest.");
        }

        if (cov.ControlDropped > 0)
            list.Add(
                $"{cov.ControlDropped} day(s) dropped from the control site's windows "
              + $"({StudyCoverage.Causes(cov.ControlOutages)}). A "
              + "difference-in-differences is only as sound as the weaker of its two series, so "
              + "the adjustment below rests on fewer control days than it appears to.");

        if (cov.Unbalanced)
            list.Add(
                $"The windows are now unequal: {cov.TreatedBefore.DaysUsable} usable days before "
              + $"against {cov.TreatedAfter.DaysUsable} after. Means remain comparable, but the "
              + "shorter side carries more day-of-week imbalance, and if the lost days were "
              + "weekdays the comparison is tilted and not merely noisier.");

        if (!s.HasControl)
            list.Add("No control site. Everything that changed in these weeks for reasons "
                   + "unrelated to the intervention — weather, season, fuel prices, roadworks "
                   + "elsewhere — is still inside this result. Read it as a description of what "
                   + "happened, not as a measurement of what the intervention caused.");

        var thin = metrics.Where(m => m.TreatedAfter.N < 7 || m.TreatedBefore.N < 7).ToList();
        if (thin.Count > 0)
            list.Add($"Fewer than seven days in a window for {thin.Count} metric(s). "
                   + "A window shorter than a week cannot average out the day-of-week pattern, "
                   + "so those intervals are wide for a reason.");

        var none = metrics.Where(m => m.Headline is null).ToList();
        if (none.Count > 0)
            list.Add($"{none.Count} metric(s) had too few observations to carry an interval at all. "
                   + "They are shown without one rather than with an estimated one.");

        list.Add("The windows are consecutive stretches of calendar time, not matched on weather. "
               + "A control site absorbs weather only to the extent that it had the same weather.");

        return list;
    }

    public static string Label(StudyMetric m) => m switch
    {
        StudyMetric.AllRoadUsers => "All road users",
        StudyMetric.MotorVehicles => "Motor vehicles",
        StudyMetric.Cyclists => "Cyclists",
        StudyMetric.Pedestrians => "Pedestrians",
        StudyMetric.AverageSpeed => "Average vehicle speed",
        StudyMetric.Conflicts => "Conflicts",
        _ => m.ToString()
    };

    static string Unit(StudyMetric m) => m switch
    {
        StudyMetric.AverageSpeed => "km/h",
        _ => "per day"
    };

    /// <summary>
    /// Whether a fall is the good outcome. Used only to colour the result, never
    /// to decide significance — the statistics do not know what anyone wanted.
    /// Meaningless unless <see cref="HasIntendedDirection"/> is also true.
    /// </summary>
    static bool LowerIsBetter(StudyMetric m) =>
        m is StudyMetric.AverageSpeed or StudyMetric.Conflicts;

    /// <summary>
    /// Whether "better" is even defined for this metric.
    ///
    /// Faster traffic and more conflicts are worse in every urban scheme, and
    /// more people walking or cycling is the point of the ones that target them.
    /// Traffic volume is not like that: a protected bike lane counts a fall in
    /// motor traffic as success, a town-centre access scheme counts the same fall
    /// as damage, and nothing in the data says which one was being attempted.
    ///
    /// Where the direction is undefined the product reports the change and stops.
    /// Calling a 12% fall in motor traffic a "worsening" in a document a council
    /// reads is not a rounding error in tone — it is the system asserting an
    /// objective nobody gave it, against a scheme that may have been designed to
    /// produce exactly that result.
    /// </summary>
    public static bool HasIntendedDirection(StudyMetric m) =>
        m is not (StudyMetric.AllRoadUsers or StudyMetric.MotorVehicles);

    /// <summary>One value per local day, which is the unit of observation for every test.</summary>
    async Task<List<double>> SeriesAsync(int siteId, StudyMetric m, DateTime fromUtc, DateTime toUtc) =>
        (await DatedSeriesAsync(siteId, m, fromUtc, toUtc)).Select(d => d.Value).ToList();

    /// <summary>
    /// The same series with its dates kept, for an evidence pack that has to show
    /// the reader the rows the conclusion was computed from. A result nobody can
    /// recompute is a claim, not a measurement.
    /// </summary>
    public async Task<List<DailyValue>> DatedSeriesAsync(
        int siteId, StudyMetric m, DateTime fromUtc, DateTime toUtc)
    {
        var sql = m switch
        {
            StudyMetric.Conflicts =>
                $"SELECT date(OccurredUtc, {LocalShift}) AS d, COUNT(*) FROM SafetyEvents " +
                "WHERE SiteId = $s AND OccurredUtc >= $f AND OccurredUtc < $t GROUP BY d ORDER BY d",

            StudyMetric.AverageSpeed =>
                $"SELECT date(BucketStartUtc, {LocalShift}) AS d, AVG(AvgSpeedKph) FROM CountBuckets " +
                "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t " +
                $"AND {MotorVehicles} AND AvgSpeedKph > 0 GROUP BY d ORDER BY d",

            _ =>
                $"SELECT date(BucketStartUtc, {LocalShift}) AS d, SUM(\"Count\") FROM CountBuckets " +
                "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t" +
                ClassFilter(m) + " GROUP BY d ORDER BY d"
        };

        await using var c = new SqliteConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$s", siteId);
        cmd.Parameters.AddWithValue("$f", fromUtc);
        cmd.Parameters.AddWithValue("$t", toUtc);

        var byDay = new Dictionary<string, double>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            if (!r.IsDBNull(1)) byDay[r.GetString(0)] = r.GetDouble(1);

        // Days the site was not measuring for long enough to trust a daily total.
        // They are dropped rather than scaled, for the reasons set out on
        // Coverage — and dropping them matters most for the zero-fill below. A
        // day with no counts because nobody drove past is a real zero; a day with
        // no counts because the camera was dead is not, and letting it in as a
        // hard zero would read a broken sensor as a perfectly safe junction.
        var unusable = await coverage.UnusableDaysAsync(siteId, fromUtc, toUtc);

        // Fill the window day by day. A day on which nothing was counted is a
        // real zero and must enter the series as one: conflicts are rare, so
        // dropping the quiet days would turn "0.3 conflicts a day" into "1.0 a
        // day" and leave no variance for any test to work with.
        //
        // A missing speed is not a speed of zero, so that metric skips the day
        // instead.
        var values = new List<DailyValue>();
        var fillZeros = m != StudyMetric.AverageSpeed;

        for (var d = SiteClock.ToLocal(fromUtc).Date; d < SiteClock.ToLocal(toUtc).Date; d = d.AddDays(1))
        {
            var key = d.ToString("yyyy-MM-dd");
            if (unusable.Contains(key)) continue;
            if (byDay.TryGetValue(key, out var v)) values.Add(new(DateOnly.FromDateTime(d), v));
            else if (fillZeros) values.Add(new(DateOnly.FromDateTime(d), 0));
        }

        return values;
    }

    /// <summary>Car, Truck, Bus, Motorcycle — named from the enum so a reordering cannot silently change it.</summary>
    static readonly string MotorVehicles =
        $"Class IN ({(int)RoadUserClass.Car},{(int)RoadUserClass.Truck}," +
        $"{(int)RoadUserClass.Bus},{(int)RoadUserClass.Motorcycle})";

    static string ClassFilter(StudyMetric m) => m switch
    {
        StudyMetric.MotorVehicles => $" AND {MotorVehicles}",
        StudyMetric.Cyclists => $" AND Class = {(int)RoadUserClass.Bicycle}",
        StudyMetric.Pedestrians => $" AND Class = {(int)RoadUserClass.Pedestrian}",
        _ => ""
    };
}
