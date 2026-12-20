using System.Globalization;
using System.Text;
using Gatevio.Web.Components.Viz;
using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

public record ClassTotal(RoadUserClass Cls, long Count)
{
    public string Label => Palette.Label(Cls);
}

public record CountReportData(
    Site Site,
    string CustomerName,
    DateTime FromUtc,
    DateTime ToUtc,
    DateTime GeneratedUtc,
    long Total,
    double DailyMean,
    List<ClassTotal> Classes,
    List<DailyValue> Days,
    WindowCoverage Coverage,
    SiteModel? Model,
    SiteAccuracy? Accuracy,
    double? BandPct,
    SiteAadt Annual,
    List<Caveat> Caveats)
{
    public long ActiveTotal => Classes
        .Where(c => c.Cls is RoadUserClass.Pedestrian or RoadUserClass.Bicycle or RoadUserClass.Scooter)
        .Sum(c => c.Count);

    public double ActiveShare => Total > 0 ? (double)ActiveTotal / Total : 0;
}

/// <summary>
/// The periodic count report, as a file.
///
/// The reports page showed these figures on screen and said the active-modes tab
/// was "built for grant reporting", which a web page is not: a grant report is
/// attached to a submission. The only document this product produced was the
/// evidence pack, and that is tied to a study. So the recurring deliverable of a
/// traffic data contract — here is what we measured this month — had no way of
/// leaving the building except a screenshot.
///
/// Everything built before this has to appear here, because this is the document
/// that actually goes out. A report that quotes the total and drops the coverage,
/// the detector and the band would undo twelve features at the moment the data
/// leaves, and whatever it dropped would be the one thing nobody downstream could
/// reconstruct.
/// </summary>
public class CountReport(
    string connectionString,
    IDbContextFactory<GatevioDb> dbFactory,
    Coverage coverage,
    ModelRegistry models,
    AccuracyService accuracy,
    AnnualAverage annual)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public async Task<CountReportData?> BuildAsync(
        int siteId, DateTime fromUtc, DateTime toUtc, int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        // The tenant filter goes inside the query, so another customer's site is
        // not found rather than forbidden.
        var site = await db.Sites.AsNoTracking()
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(s =>
                s.Id == siteId && (customerId == null || s.CustomerId == customerId));

        if (site is null) return null;

        var cov = await coverage.ForWindowAsync(siteId, fromUtc, toUtc);
        var unusable = cov.Days.Where(d => !d.Usable)
            .Select(d => d.Day.ToString("yyyy-MM-dd")).ToHashSet();

        var (classes, days) = await TotalsAsync(siteId, fromUtc, toUtc, unusable);

        long total = classes.Sum(c => c.Count);
        double mean = days.Count > 0 ? days.Average(d => d.Value) : 0;

        var acc = await accuracy.GetSiteAccuracyAsync(siteId);
        var model = await models.ForSiteAsync(siteId);

        double? band = model?.AccuracyStale == true
            ? null
            : AccuracyService.WeightedBand(acc, classes.Select(c => (c.Cls, c.Count))) * 100;

        var caveats = new List<Caveat>();

        if (!cov.Complete)
            caveats.Add(new("incomplete_coverage",
                $"{cov.DaysDropped} day(s) of this period are not in the totals below. The site "
              + $"measured {cov.Fraction:P1} of the window"
              + (cov.Outages.Count > 0
                    ? $" ({string.Join(", ", cov.Outages.Select(o => Services.Coverage.Describe(o.Cause).ToLowerInvariant()).Distinct())})"
                    : "")
              + ". Those days are excluded rather than estimated, so the total is the sum of "
              + "days actually watched and is NOT a figure for the whole period. The daily mean "
              + "is the better comparison across periods of unequal length."));

        if (cov.Outages.Any(o => o.ToUtc == null))
            caveats.Add(new("site_currently_down",
                "The site was still not reporting when this report was generated. A later run "
              + "over the same period will show a larger total once the gap is closed, which is "
              + "a recovery rather than growth."));

        var changes = await models.ChangesInWindowAsync(siteId, fromUtc, toUtc);
        foreach (var c in changes)
            caveats.Add(new("model_changed_in_window",
                $"The detector changed from {c.From.Name} to {c.To.Name} on "
              + $"{SiteClock.ToLocal(c.AtUtc):d MMMM yyyy}, inside this period. Comparing the "
              + "part before that date with the part after compares two instruments."));

        if (acc.Runs == 0)
            caveats.Add(new("never_validated",
                "This site has never been checked against a hand count. The totals are what the "
              + "system measured, with no independent evidence of how close that is."));
        else if (model?.AccuracyStale == true)
            caveats.Add(new("accuracy_not_measured_on_running_model",
                $"The {acc.Runs} validation run(s) here measured an earlier model version, not "
              + $"{model.Current?.Name ?? "the one running"}. No error band is stated for these "
              + "totals, because carrying the old one across a retrain would make it a claim."));

        var ann = await annual.ForSiteAsync(site);
        if (ann.Standing != AadtStanding.Publishable)
            caveats.Add(new("not_an_annual_average",
                $"The daily mean in this report is for {days.Count} measured day(s) in this "
              + "period. It is not an annual average and must not be entered as AADT on a "
              + "submission: "
              + (ann.DaysOfRecord < AnnualAverage.DaysForAYear
                    ? $"this site holds {ann.DaysOfRecord} days of record, and "
                    + $"{AnnualAverage.DaysForAYear} are needed"
                    + (ann.EarliestPublishable is DateOnly ep
                        ? $", earliest {ep:d MMMM yyyy}."
                        : ".")
                    : $"{ann.MonthsShort.Count} full month(s) in the record fall below "
                    + $"{AnnualAverage.MinValidDaysPerMonth} usable days.")));

        return new CountReportData(
            site, site.Customer?.Name ?? "", fromUtc, toUtc, DateTime.UtcNow,
            total, mean, classes, days, cov, model, acc,
            band is double b ? Math.Round(b, 2) : null, ann, caveats);
    }

    async Task<(List<ClassTotal>, List<DailyValue>)> TotalsAsync(
        int siteId, DateTime fromUtc, DateTime toUtc, HashSet<string> unusable)
    {
        await using var c = new SqliteConnection(connectionString);
        await c.OpenAsync();

        var classes = new List<ClassTotal>();
        var days = new List<DailyValue>();

        await using (var cmd = c.CreateCommand())
        {
            // Days the site was not measuring are excluded here rather than
            // subtracted later, so the class totals and the day table cannot
            // disagree about which days the report covers.
            cmd.CommandText =
                "SELECT Class, SUM(\"Count\") FROM CountBuckets " +
                "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t " +
                "AND date(BucketStartUtc, '-8 hours') NOT IN (SELECT value FROM json_each($x)) " +
                "GROUP BY Class ORDER BY SUM(\"Count\") DESC";
            Bind(cmd, siteId, fromUtc, toUtc, unusable);

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                if (!r.IsDBNull(1)) classes.Add(new((RoadUserClass)r.GetInt32(0), r.GetInt64(1)));
        }

        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText =
                "SELECT date(BucketStartUtc, '-8 hours') AS d, SUM(\"Count\") FROM CountBuckets " +
                "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t " +
                "AND date(BucketStartUtc, '-8 hours') NOT IN (SELECT value FROM json_each($x)) " +
                "GROUP BY d ORDER BY d";
            Bind(cmd, siteId, fromUtc, toUtc, unusable);

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                if (!r.IsDBNull(1) && DateOnly.TryParse(r.GetString(0), out var day))
                    days.Add(new(day, r.GetDouble(1)));
        }

        return (classes, days);
    }

    static void Bind(SqliteCommand cmd, int siteId, DateTime fromUtc, DateTime toUtc,
                     HashSet<string> unusable)
    {
        cmd.Parameters.AddWithValue("$s", siteId);
        cmd.Parameters.AddWithValue("$f", fromUtc);
        cmd.Parameters.AddWithValue("$t", toUtc);
        cmd.Parameters.AddWithValue("$x",
            "[" + string.Join(",", unusable.Select(d => $"\"{d}\"")) + "]");
    }

    public string Csv(CountReportData d)
    {
        var sb = new StringBuilder();
        sb.Append("date,total_road_users\n");
        foreach (var day in d.Days)
            sb.Append($"{day.Day:yyyy-MM-dd},{day.Value.ToString("0", Inv)}\n");
        return sb.ToString();
    }

    public string Html(CountReportData d)
    {
        var from = SiteClock.ToLocal(d.FromUtc);
        var to = SiteClock.ToLocal(d.ToUtc).AddDays(-1);
        var title = $"{d.Site.Name} — count report";

        var sb = DocumentShell.Open(title);
        string H(string s) => DocumentShell.Escape(s);

        sb.Append($"<h1>{H(d.Site.Name)}</h1>\n");
        sb.Append($"<div class=\"sub\">{H(d.CustomerName)}<br>"
                + $"{from:d MMMM yyyy} – {to:d MMMM yyyy} · "
                + $"report generated {d.GeneratedUtc:d MMMM yyyy HH:mm} UTC</div>\n");

        sb.Append($"<div class=\"lede\"><b>{d.Total:N0} road users</b> over "
                + $"{d.Days.Count} measured day(s), a mean of {d.DailyMean:N0} a day"
                + (d.BandPct is double bp ? $", ±{bp.ToString("0.0", Inv)}% measurement." : ".")
                + "</div>\n");

        // Caveats first. The total above is the number that gets quoted, so the
        // grounds for doubting it have to be read before it is, not after.
        if (d.Caveats.Count > 0)
        {
            sb.Append("<h2>Read this first</h2>\n");
            foreach (var c in d.Caveats)
                sb.Append($"<div class=\"warn\"><b>{H(Headline(c.Code))}</b>{H(c.Detail)}</div>\n");
        }

        sb.Append("<h2>By road user class</h2>\n<table>\n");
        sb.Append("<thead><tr><th>Class</th><th class=\"n\">Count</th><th class=\"n\">Share</th>"
                + "<th class=\"n\">Error band</th></tr></thead>\n<tbody>\n");
        foreach (var c in d.Classes)
        {
            var cls = d.Accuracy?.For(c.Cls);
            var cell = cls is { Sufficient: true, Ci95: double ci } && d.Model?.AccuracyStale != true
                ? $"±{(ci * 100).ToString("0.0", Inv)}%"
                : "<span class=\"muted\">not stated</span>";

            sb.Append($"<tr><td>{H(c.Label)}</td><td class=\"n\">{c.Count:N0}</td>"
                    + $"<td class=\"n\">{(d.Total > 0 ? (double)c.Count / d.Total : 0):P1}</td>"
                    + $"<td class=\"n\">{cell}</td></tr>\n");
        }
        sb.Append($"<tr><td><b>Total</b></td><td class=\"n\"><b>{d.Total:N0}</b></td>"
                + "<td class=\"n\"></td><td class=\"n\">"
                + (d.BandPct is double b2 ? $"<b>±{b2.ToString("0.0", Inv)}%</b>" : "<span class=\"muted\">not stated</span>")
                + "</td></tr>\n");
        sb.Append("</tbody></table>\n");

        sb.Append("<p class=\"small muted\">Walking, cycling and scooters together: "
                + $"{d.ActiveTotal:N0}, {d.ActiveShare:P1} of all road users. These are counted, "
                + "not modelled or sampled from a panel, which is what an active-travel reporting "
                + "condition asks for.</p>\n");

        sb.Append("<h2>How this was measured</h2>\n<table>\n");
        Row("Period", $"{from:d MMM yyyy} – {to:d MMM yyyy} "
          + $"<span class=\"small muted\">({d.Coverage.DaysInWindow} days)</span>");
        Row("Days in the totals", d.Coverage.Complete
            ? $"{d.Days.Count}, the whole period"
            : $"{d.Days.Count} of {d.Coverage.DaysInWindow} — "
            + $"{d.Coverage.DaysDropped} below {Services.Coverage.MinUsableDay:P0} coverage and excluded");
        Row("Detector", d.Model?.Current is ModelVersion mv
            ? $"{H(mv.Name)} <span class=\"small muted\">running since "
            + $"{(d.Model.Since is DateTime si ? SiteClock.ToLocal(si).ToString("d MMM yyyy") : "—")}</span>"
            : "<span class=\"muted\">not recorded</span>");
        Row("Validation", d.Accuracy is { Runs: > 0 } a
            ? $"{a.Runs} run(s), last {(a.LastValidatedUtc is DateTime lv ? SiteClock.ToLocal(lv).ToString("d MMM yyyy") : "—")}"
            + (d.Model?.AccuracyStale == true ? " <span class=\"muted\">— on an earlier model version</span>" : "")
            : "<span class=\"muted\">never validated against a hand count</span>");
        Row("Annual average", d.Annual.Aadt is double aa
            ? $"{aa:N0} a day <span class=\"small muted\">({d.Annual.AnnualFrom:d MMM yyyy} – "
            + $"{d.Annual.AnnualTo:d MMM yyyy})</span>"
            : "<span class=\"muted\">not available — see the note above; the mean in this report "
            + "is for this period only</span>");
        Row("Unit", "One value per local day. A day the site was not measuring for at least "
          + $"{Services.Coverage.MinUsableDay:P0} of its hours is left out rather than scaled up, "
          + "because the missing hours are not like the hours that are present.");
        sb.Append("</tbody></table>\n");

        sb.Append("<h2>Daily totals</h2>\n");
        sb.Append("<p class=\"small muted\">The rows the figures above were computed from, so the "
                + "arithmetic can be checked. A date absent here was not measured.</p>\n");
        sb.Append("<table>\n<thead><tr><th>Date</th><th class=\"n\">Road users</th></tr></thead>\n<tbody>\n");
        foreach (var day in d.Days)
            sb.Append($"<tr><td>{day.Day:ddd d MMM yyyy}</td>"
                    + $"<td class=\"n\">{day.Value:N0}</td></tr>\n");
        sb.Append("</tbody></table>\n");

        DocumentShell.Close(sb, d.CustomerName, d.GeneratedUtc,
            "This report records measurements of road users.");

        return sb.ToString();

        void Row(string k, string v) =>
            sb.Append($"<tr><td style=\"width:30%\"><b>{H(k)}</b></td><td>{v}</td></tr>\n");
    }

    static string Headline(string code) => code switch
    {
        "incomplete_coverage" => "Days are missing from this period",
        "site_currently_down" => "The site is still not reporting",
        "model_changed_in_window" => "The detector changed inside this period",
        "never_validated" => "This site has never been validated against a hand count",
        "accuracy_not_measured_on_running_model" => "No error band is stated for these totals",
        "not_an_annual_average" => "This is not an annual average",
        _ => code
    };
}
