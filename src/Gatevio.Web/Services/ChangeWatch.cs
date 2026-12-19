using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>Why a site and metric was not tested at all.</summary>
public enum SkipReason
{
    None,
    /// <summary>The detector changed inside one of the windows. Any shift is confounded.</summary>
    ModelChanged,
    /// <summary>A recorded intervention covers these weeks. The change is explained, not news.</summary>
    PlannedWork,
    /// <summary>Not enough days of data on one side to compare.</summary>
    TooLittleData,
    /// <summary>Down as of this run, so the recent figure is still falling.</summary>
    NotReporting
}

public record MetricChange(
    Site Site,
    StudyMetric Metric,
    Estimate Change,
    double PValue,
    double BaselineMean,
    double RecentMean,
    bool Flagged);

public record SkippedSite(Site Site, SkipReason Reason, string Detail);

public record WatchReport(
    List<MetricChange> Changes,
    List<SkippedSite> Skipped,
    int TestsRun,
    double? Threshold,
    double Q,
    int BaselineDays,
    int RecentDays)
{
    public List<MetricChange> Flagged => Changes.Where(c => c.Flagged).ToList();

    /// <summary>
    /// How many would have been raised by testing each site on its own at 95%.
    /// Printed next to the real figure because the gap between them is the
    /// argument for correcting at all, and it is invisible otherwise.
    /// </summary>
    public int UncorrectedCount => Changes.Count(c => c.Change.Significant);

    public int SitesFlagged => Flagged.Select(c => c.Site.Id).Distinct().Count();
    public double ExpectedFalse => Flagged.Count * Q;
}

/// <summary>
/// What changed at sites nobody was watching.
///
/// A before/after study answers "did the thing we built work". This answers the
/// question that pays for continuous measurement in the first place: a city has
/// fifty locations and looks at three, and the product earns its renewal by
/// saying which of the other forty-seven is worth a look this week.
///
/// The trap is obvious once stated and almost universally fallen into. Eleven
/// sites by six metrics is sixty-six tests; at the usual 5% each, three of them
/// come back positive every single run from noise alone. A tool that raises
/// three false alarms a week is one the customer stops opening, which costs more
/// than missing a real change would have.
/// </summary>
public class ChangeWatch(
    StudyService studies,
    IDbContextFactory<GatevioDb> dbFactory)
{
    public const int BaselineDays = 28;
    public const int RecentDays = 14;

    /// <summary>
    /// Accepted false discovery rate. One in ten of the sites raised will be
    /// noise, which is stated on the page rather than buried: the engineer who
    /// drives out to look is entitled to know the rate before they go.
    /// </summary>
    public const double Q = 0.10;

    static readonly StudyMetric[] Metrics = Enum.GetValues<StudyMetric>();

    public async Task<WatchReport> RunAsync(int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var sites = await db.Sites.AsNoTracking()
            .Where(s => customerId == null || s.CustomerId == customerId)
            .OrderBy(s => s.Name)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var recentFrom = now.AddDays(-RecentDays);
        var baselineFrom = recentFrom.AddDays(-BaselineDays);

        var siteIds = sites.Select(s => s.Id).ToList();

        // An intervention we were told about explains its own effect. Reporting
        // it as a discovery would be the product being surprised by a thing the
        // customer asked it to measure.
        var planned = await db.Studies.AsNoTracking()
            .Where(s => siteIds.Contains(s.SiteId) && s.InterventionUtc > baselineFrom)
            .ToListAsync();

        var deployments = await db.ModelDeployments.AsNoTracking()
            .Include(d => d.ModelVersion)
            .Where(d => siteIds.Contains(d.SiteId) && d.FromUtc > baselineFrom)
            .ToListAsync();

        var open = await db.DataOutages.AsNoTracking()
            .Where(o => siteIds.Contains(o.SiteId) && o.ToUtc == null)
            .ToListAsync();

        var skipped = new List<SkippedSite>();
        var candidates = new List<(Site Site, StudyMetric Metric, Sample B, Sample R)>();

        foreach (var site in sites)
        {
            if (planned.FirstOrDefault(p => p.SiteId == site.Id) is Study study)
            {
                skipped.Add(new(site, SkipReason.PlannedWork,
                    $"\u201c{study.Title}\u201d on "
                  + $"{SiteClock.ToLocal(study.InterventionUtc):d MMM yyyy}. "
                  + "A recorded intervention explains its own effect; it belongs in the "
                  + "before/after study, not here."));
                continue;
            }

            // The detector changing inside a window shifts the numbers without
            // anything happening on the street. Raising that as a change would
            // send someone out to look at a junction that did not move.
            if (deployments.FirstOrDefault(d => d.SiteId == site.Id) is ModelDeployment dep)
            {
                skipped.Add(new(site, SkipReason.ModelChanged,
                    $"Detector moved to {dep.ModelVersion?.Name ?? "a new version"} on "
                  + $"{SiteClock.ToLocal(dep.FromUtc):d MMM yyyy}, inside these weeks. Any shift "
                  + "here is partly the new detector and cannot be attributed to the street."));
                continue;
            }

            // A site that is down right now has a recent figure that is still
            // falling. Comparing it to a full baseline would raise the outage as
            // a change — with a p-value, which is how a tool loses its reader.
            if (open.FirstOrDefault(o => o.SiteId == site.Id) is DataOutage down)
            {
                skipped.Add(new(site, SkipReason.NotReporting,
                    $"{Coverage.Describe(down.Cause)} since "
                  + $"{SiteClock.ToLocal(down.FromUtc):d MMM HH:mm}, still open. The recent "
                  + "weeks are incomplete and will keep falling short until it is back, so any "
                  + "fall measured here would be the outage rather than the street."));
                continue;
            }

            bool any = false;
            foreach (var m in Metrics)
            {
                var baseline = Sample.From(
                    (await studies.DatedSeriesAsync(site.Id, m, baselineFrom, recentFrom))
                        .Select(d => d.Value).ToList());
                var recent = Sample.From(
                    (await studies.DatedSeriesAsync(site.Id, m, recentFrom, now))
                        .Select(d => d.Value).ToList());

                if (baseline.N < 7 || recent.N < 7) continue;

                candidates.Add((site, m, baseline, recent));
                any = true;
            }

            if (!any)
            {
                skipped.Add(new(site, SkipReason.TooLittleData,
                    "Fewer than seven days on one side of the comparison. A week is the "
                  + "shortest span that contains every day of the week once, and traffic "
                  + "differs more between a Tuesday and a Sunday than most real changes do."));
            }
        }

        // Every test is corrected against every other, in one family. Doing it
        // per site would defeat the point: the multiplicity is across the fleet,
        // which is exactly where the customer is not looking.
        var scored = new List<MetricChange>();
        foreach (var (site, metric, b, r) in candidates)
        {
            var est = Stats.Difference(r, b);
            var p = Stats.PValue(r, b);
            if (est is not Estimate e || p is not double pv) continue;

            scored.Add(new MetricChange(site, metric, e, pv, b.Mean, r.Mean, false));
        }

        var threshold = Stats.BenjaminiHochbergThreshold(
            scored.Select(s => s.PValue).ToList(), Q);

        var final = scored
            .Select(s => s with { Flagged = threshold is double t && s.PValue <= t })
            .OrderBy(s => s.PValue)
            .ToList();

        return new WatchReport(
            final, skipped, final.Count, threshold, Q, BaselineDays, RecentDays);
    }
}
