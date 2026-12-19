using System.Globalization;
using System.Text;
using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>
/// Something a customer can hand to someone who has no Gatevio login.
///
/// This is the first output of the product that survives without the product.
/// A city does not buy a dashboard; it buys the ability to defend a decision in
/// a council chamber, a funding application or a plan annex, months later, to
/// people who were not in the room and who may be looking for a reason to say
/// no. A screen cannot do that. A file can.
///
/// The pack is deliberately built to argue against itself wherever the evidence
/// is thin: an unvalidated site, a study with no control, a metric the camera
/// that produced it was never able to measure. A document that volunteers its
/// own weaknesses is the one that survives a hostile reading — and the sector's
/// usual before/after deliverable, two totals and a percentage, does not.
/// </summary>
public class EvidencePack(
    StudyService studies,
    AccuracyService accuracy,
    CameraService cameras,
    ModelRegistry models,
    IDbContextFactory<GatevioDb> dbFactory)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// A problem with the evidence that the reader is entitled to know about
    /// before they read the result, not after.
    /// </summary>
    public record Warning(string Headline, string Detail);

    public record Pack(
        StudyResult Result,
        SiteAccuracy? Accuracy,
        List<ValidationRunRow> ValidationRuns,
        List<AssessedCamera> SiteCameras,
        List<Warning> Warnings,
        DateTime GeneratedUtc,
        string CustomerName)
    {
        public double ValidatedHours => ValidationRuns.Sum(r => (r.ToUtc - r.FromUtc).TotalHours);
        public long HandCounted => ValidationRuns.Sum(r => r.GroundTruthTotal);
    }

    // --- assembly ----------------------------------------------------------

    public async Task<Pack?> BuildAsync(int studyId, int? customerId)
    {
        var result = await studies.GetResultAsync(studyId, customerId);
        if (result is null) return null;

        var acc = await accuracy.GetSiteAccuracyAsync(result.Study.SiteId);
        var runs = await accuracy.GetRunsAsync(customerId, result.Study.SiteId);

        var portfolio = await cameras.GetPortfolioAsync(customerId);
        var siteCams = portfolio.Cameras
            .Where(c => c.Camera.SiteId == result.Study.SiteId)
            .ToList();

        await using var db = await dbFactory.CreateDbContextAsync();
        var customerName = await db.Sites.AsNoTracking()
            .Where(s => s.Id == result.Study.SiteId)
            .Select(s => s.Customer!.Name)
            .FirstOrDefaultAsync() ?? "";

        var modelChanges = await models.ChangesAcrossStudyAsync(result.Study);

        return new Pack(result, acc, runs, siteCams,
            Warnings(result, acc, siteCams, modelChanges), DateTime.UtcNow, customerName);
    }

    /// <summary>
    /// A model change inside the measurement windows, stated in the words a
    /// reader needs rather than as a version number.
    ///
    /// This warning outranks the others in the list because it is the only one
    /// that can make the headline figure wrong rather than merely uncertain. If
    /// the detector changed between the two windows, part of the difference is
    /// the detector, and nothing downstream separates the two.
    /// </summary>
    static Warning? ModelWarning(List<ModelChangeInWindow> changes)
    {
        if (changes.Count == 0) return null;

        var inside = changes.Where(c => c.InBeforeWindow || c.InAfterWindow).ToList();
        var between = changes.Where(c => c.BetweenWindows).ToList();

        var detail = new List<string>();

        foreach (var c in inside)
        {
            var which = c.InBeforeWindow ? "before" : "after";
            detail.Add($"The detector changed from {c.From.Name} to {c.To.Name} on "
                     + $"{SiteClock.ToLocal(c.AtUtc):d MMMM yyyy}, inside the {which} window. "
                     + $"That window's numbers are a blend of two instruments, so its mean is "
                     + "not a measurement of anything in particular.");
        }

        foreach (var c in between)
        {
            detail.Add($"The detector changed from {c.From.Name} to {c.To.Name} on "
                     + $"{SiteClock.ToLocal(c.AtUtc):d MMMM yyyy}, between the two windows. "
                     + "The before window was measured by one instrument and the after window "
                     + "by another, so the difference reported here contains the change in the "
                     + "street and the change in the detector, with no way to separate them "
                     + "from this data.");
        }

        detail.Add("What would fix it: re-measure both windows with the current version "
                 + "against the stored footage, or validate both versions at this site and "
                 + "state the difference between them. Until one of those is done, treat the "
                 + "headline figures as indicative and do not use them to justify spending.");

        return new Warning(
            inside.Count > 0
                ? "The detector changed inside a measurement window"
                : "The detector changed between the two windows",
            string.Join(" ", detail));
    }

    /// <summary>
    /// Everything that would weaken this result if a reader found it themselves.
    /// Each one is here because finding it in someone else's hands is worse than
    /// printing it in your own.
    /// </summary>
    static List<Warning> Warnings(
        StudyResult r, SiteAccuracy? acc, List<AssessedCamera> cams,
        List<ModelChangeInWindow> modelChanges)
    {
        var w = new List<Warning>();

        // First in the list on purpose: it is the only warning here that can make
        // the headline figure wrong rather than merely uncertain.
        if (ModelWarning(modelChanges) is Warning mw) w.Add(mw);

        // Second, because the day table further down is the thing a reader checks
        // the arithmetic against, and days missing from it would otherwise look
        // like a transcription error in this pack rather than an outage at the
        // kerb.
        if (r.Coverage.AnyDropped)
        {
            var detail =
                $"{r.Coverage.TreatedDropped} day(s) at the measured site "
              + $"({StudyCoverage.Causes(r.Coverage.TreatedOutages)})"
              + (r.Coverage.ControlDropped > 0
                    ? $" and {r.Coverage.ControlDropped} at the control "
                    + $"({StudyCoverage.Causes(r.Coverage.ControlOutages)})"
                    : "")
              + $" fell below {Coverage.MinUsableDay:P0} coverage and are absent from "
              + "the day table below. They were dropped rather than scaled, so every figure here "
              + "is computed from days the site was actually watching"
              + (r.Coverage.Unbalanced
                    ? $" — but the windows are now unequal, "
                    + $"{r.Coverage.TreatedBefore.DaysUsable} before against "
                    + $"{r.Coverage.TreatedAfter.DaysUsable} after, which tilts the comparison if "
                    + "the lost days were weekdays."
                    : ".");

            w.Add(new("Days are missing from the record", detail));
        }

        if (acc is null || acc.Runs == 0)
        {
            w.Add(new("This site has never been validated against a hand count",
                "Every figure in this pack is what the system measured, with no independent "
              + "check of how close that is to what actually passed. The result may still be "
              + "right; nothing here demonstrates it. A validation run is a few hours of work "
              + "and should be done before this pack is used to justify spending."));
        }
        else if (acc.Runs < AccuracyService.MinRunsForInterval)
        {
            w.Add(new($"Validated {acc.Runs} time(s) — too few to state an error band",
                $"An error band needs at least {AccuracyService.MinRunsForInterval} independent "
              + "validation runs before it means anything. The checks that were done are listed "
              + "below and did not find a problem, but a band computed from this many runs would "
              + "be a guess wearing a decimal point."));
        }

        if (!r.Study.HasControl)
        {
            w.Add(new("No control site",
                "Changes caused by the intervention and changes that happened anyway — weather, "
              + "season, fuel prices, roadworks elsewhere — are not separated in this result. "
              + "It describes what happened at this location; it does not establish what caused it."));
        }

        // The cross-check that only exists because the camera assessment does:
        // a metric reported from a camera that was never able to carry it.
        if (cams.Count > 0)
        {
            foreach (var m in r.Metrics)
            {
                var needed = RequiredOutput(m.Metric);
                var supported = cams.Any(c =>
                    c.Verdict.Outputs.Any(o => o.Output == needed && o.Supported));

                if (!supported)
                {
                    var labels = string.Join(", ", cams.Select(c => c.Camera.Label));
                    w.Add(new($"No camera at this site is rated for {StudyService.Label(m.Metric).ToLowerInvariant()}",
                        $"This site is fed by {labels}, and none of them meets the published "
                      + $"threshold for {CameraAssessment.Label(needed).ToLowerInvariant()}. "
                      + "The figure is reported because it was produced, not because the source "
                      + "was judged capable of producing it. Treat it as indicative and read the "
                      + "camera assessment before quoting it."));
                }
            }
        }

        return w;
    }

    /// <summary>What a camera must be able to do before a metric means anything.</summary>
    static CameraOutput RequiredOutput(StudyMetric m) => m switch
    {
        StudyMetric.AllRoadUsers => CameraOutput.VolumeCounts,
        StudyMetric.MotorVehicles => CameraOutput.ClassSplit,
        StudyMetric.Cyclists => CameraOutput.ActiveModes,
        StudyMetric.Pedestrians => CameraOutput.ActiveModes,
        StudyMetric.AverageSpeed => CameraOutput.SpeedProfile,
        StudyMetric.Conflicts => CameraOutput.ConflictAnalysis,
        _ => CameraOutput.VolumeCounts
    };

    // --- the daily series, which is the part that lets a reader recompute ----

    public async Task<string> SeriesCsvAsync(Pack p)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Gatevio evidence pack — daily series");
        sb.AppendLine($"# study,{Csv(p.Result.Study.Title)}");
        sb.AppendLine($"# site,{Csv(p.Result.SiteName)}");
        sb.AppendLine($"# generated,{p.GeneratedUtc:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine("#");
        sb.AppendLine("# One row per local day per metric. These are the values the tests were");
        sb.AppendLine("# run on, not a re-aggregation of them. A day with no activity enters a");
        sb.AppendLine("# count series as a zero; a day with no speed reading is absent instead,");
        sb.AppendLine("# because a missing speed is not a speed of zero.");
        sb.AppendLine();
        sb.AppendLine("site_role,site,metric,unit,window,day,value");

        var wdw = p.Result.Windows;

        foreach (var m in p.Result.Metrics)
        {
            await Rows("treated", p.Result.SiteName, p.Result.Study.SiteId, m);
            if (p.Result.Study.ControlSiteId is int cid)
                await Rows("control", p.Result.ControlSiteName ?? "", cid, m);
        }

        return sb.ToString();

        async Task Rows(string role, string siteName, int siteId, MetricResult m)
        {
            foreach (var (label, from, to) in new[]
            {
                ("before", wdw.BeforeFrom, wdw.BeforeTo),
                ("after", wdw.AfterFrom, wdw.AfterTo)
            })
            {
                var series = await studies.DatedSeriesAsync(siteId, m.Metric, from, to);
                foreach (var d in series)
                    sb.AppendLine(string.Join(',',
                        role, Csv(siteName), Csv(StudyService.Label(m.Metric)), Csv(m.Unit),
                        label, d.Day.ToString("yyyy-MM-dd"),
                        d.Value.ToString("0.###", Inv)));
            }
        }
    }

    static string Csv(string s) =>
        s.Contains(',') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    // --- the document -------------------------------------------------------

    /// <summary>
    /// A single self-contained HTML file: no external stylesheet, no script, no
    /// font to fetch. It opens on a machine with no network, prints to PDF from
    /// any browser, and survives being emailed onward — which is how a document
    /// like this actually travels inside a public body.
    /// </summary>
    public string Html(Pack p)
    {
        var r = p.Result;
        var s = r.Study;
        var w = r.Windows;
        var sb = new StringBuilder();

        sb.Append("""
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
""");
        sb.Append($"<title>{H(s.Title)} — evidence pack</title>\n");
        sb.Append("""
<style>
  @page { margin: 18mm 16mm; }
  body { font: 11pt/1.55 Georgia, 'Times New Roman', serif; color: #1a1d21;
         max-width: 190mm; margin: 0 auto; padding: 24px; }
  h1 { font-size: 20pt; margin: 0 0 4px; line-height: 1.25; }
  h2 { font-size: 13pt; margin: 30px 0 10px; padding-bottom: 5px;
       border-bottom: 1px solid #d4d8de; }
  h3 { font-size: 11pt; margin: 18px 0 6px; }
  .sub { color: #5b626b; font-size: 10pt; margin-bottom: 20px; }
  .lede { font-size: 12pt; background: #f6f7f9; border-left: 3px solid #2f6fdb;
          padding: 12px 16px; margin: 18px 0; }
  table { border-collapse: collapse; width: 100%; margin: 10px 0; font-size: 10pt; }
  th { text-align: left; font-weight: 600; border-bottom: 1.5px solid #c8ccd3;
       padding: 6px 8px; font-size: 9pt; letter-spacing: .03em;
       text-transform: uppercase; color: #5b626b; }
  td { border-bottom: 1px solid #e8eaee; padding: 6px 8px; vertical-align: top; }
  td.n, th.n { text-align: right; font-variant-numeric: tabular-nums; }
  .warn { border: 1px solid #c9a227; background: #fdf8e8; padding: 12px 16px;
          margin: 10px 0; }
  .warn b { display: block; margin-bottom: 4px; }
  .muted { color: #5b626b; }
  .small { font-size: 9pt; }
  ul { margin: 8px 0; padding-left: 20px; }
  li { margin-bottom: 7px; }
  .up { color: #0a6b3d; } .down { color: #0a6b3d; } .flat { color: #5b626b; }
  footer { margin-top: 34px; padding-top: 10px; border-top: 1px solid #d4d8de;
           color: #5b626b; font-size: 9pt; }
  @media print { .warn { break-inside: avoid; } table { break-inside: auto; } }
</style></head><body>
""");

        // --- heading ---
        sb.Append($"<h1>{H(s.Title)}</h1>\n");
        sb.Append($"<div class=\"sub\">{H(r.SiteName)} · {H(p.CustomerName)}<br>"
                + $"Intervention {SiteClock.ToLocal(s.InterventionUtc):d MMMM yyyy} · "
                + $"pack generated {p.GeneratedUtc:d MMMM yyyy HH:mm} UTC</div>\n");

        if (!string.IsNullOrWhiteSpace(s.Intervention))
            sb.Append($"<div class=\"lede\">{H(s.Intervention)}</div>\n");

        // --- warnings, before anything that could be quoted out of context ---
        if (p.Warnings.Count > 0)
        {
            sb.Append("<h2>Read this first</h2>\n");
            sb.Append("<p class=\"muted small\">These are the grounds on which this result could "
                    + "reasonably be challenged. They are printed here, ahead of the findings, "
                    + "rather than left for a reader to discover.</p>\n");
            foreach (var warn in p.Warnings)
                sb.Append($"<div class=\"warn\"><b>{H(warn.Headline)}</b>{H(warn.Detail)}</div>\n");
        }

        // --- design ---
        sb.Append("<h2>How this was measured</h2>\n<table>\n");
        Row("Design", s.HasControl
            ? $"Controlled — compared against {H(r.ControlSiteName ?? "")}"
            : "Uncontrolled — single site, before against after");
        Row("Comparison windows",
            (r.Coverage.TreatedDropped > 0
                ? $"{s.WindowDays} days planned each side; "
                + $"{r.Coverage.TreatedBefore.DaysUsable} before and "
                + $"{r.Coverage.TreatedAfter.DaysUsable} after were measured"
                : $"{s.WindowDays} days each side, equal by construction")
            + "<br>"
            + $"<span class=\"small muted\">before {SiteClock.ToLocal(w.BeforeFrom):d MMM} – "
            + $"{SiteClock.ToLocal(w.BeforeTo).AddDays(-1):d MMM yyyy} · "
            + $"after {SiteClock.ToLocal(w.AfterFrom):d MMM} – "
            + $"{SiteClock.ToLocal(w.AfterTo).AddDays(-1):d MMM yyyy}</span>");
        Row("Washout", $"{s.WashoutDays} days discarded either side of the works, so the "
            + "settling-in period is in neither window");
        if (s.HasControl && !string.IsNullOrWhiteSpace(s.ControlRationale))
            Row("Why that control", H(s.ControlRationale));
        Row("Unit of observation", "One value per local day. Day-of-week effects stay inside "
            + "the series rather than being averaged away, which is why the intervals are the "
            + "width they are");
        sb.Append("</table>\n");

        // --- results ---
        sb.Append("<h2>What changed</h2>\n<table>\n<tr>"
                + "<th>Metric</th><th class=\"n\">Before</th><th class=\"n\">After</th>"
                + "<th class=\"n\">Change</th><th>95% interval</th><th>Reading</th></tr>\n");

        foreach (var m in r.Metrics)
        {
            var hasE = m.Headline is Estimate;
            var e = m.Headline ?? default;

            var directional = StudyService.HasIntendedDirection(m.Metric);
            var reading = !hasE ? "Not enough data"
                        : !e.Significant ? "No detectable change"
                        : directional
                            ? ((m.LowerIsBetter ? e.Value < 0 : e.Value > 0) ? "Improvement" : "Worsening")
                            : (e.Value > 0 ? "Increase" : "Decrease");
            var cls = !hasE || !e.Significant || !directional ? "flat" : "up";

            sb.Append("<tr>");
            sb.Append($"<td><b>{H(StudyService.Label(m.Metric))}</b><br>"
                    + $"<span class=\"small muted\">{H(m.Unit)}</span></td>");
            sb.Append($"<td class=\"n\">{m.TreatedBefore.Mean.ToString("N1", Inv)}</td>");
            sb.Append($"<td class=\"n\">{m.TreatedAfter.Mean.ToString("N1", Inv)}</td>");
            sb.Append($"<td class=\"n\">{(hasE ? Signed(e.Value) : "—")}</td>");
            sb.Append($"<td class=\"small\">{(hasE ? $"{Signed(e.Low)} to {Signed(e.High)}" : "—")}</td>");
            sb.Append($"<td class=\"{cls}\">{reading}</td>");
            sb.Append("</tr>\n");
        }
        sb.Append("</table>\n");
        sb.Append("<p class=\"small muted\">An interval that spans zero means the change is not "
                + "distinguishable from the week-to-week variation this site shows anyway. That is "
                + "reported as no detectable change rather than as a small effect, because at this "
                + "sample size the two are the same statement.</p>\n");

        if (r.Metrics.Any(m => !StudyService.HasIntendedDirection(m.Metric)))
            sb.Append("<p class=\"small muted\">Traffic volume is reported as an increase or a "
                    + "decrease and not as an improvement or a worsening. Whether fewer motor "
                    + "vehicles is a success depends on what this scheme set out to do, and that "
                    + "is a judgement for the authority that commissioned it, not for the system "
                    + "that counted them. Speed, conflicts and active-mode use are reported "
                    + "directionally because their intended direction is not in dispute.</p>\n");

        // --- what the control removed ---
        if (s.HasControl)
        {
            sb.Append("<h2>What the control removes</h2>\n");
            sb.Append($"<p class=\"muted small\">{H(r.ControlSiteName ?? "")} received no "
                    + "intervention. Whatever moved there in the same weeks moved for reasons "
                    + "other than this scheme, and is subtracted from the figure above.</p>\n");
            sb.Append("<table>\n<tr><th>Metric</th><th class=\"n\">Raw change here</th>"
                    + "<th class=\"n\">Change at control</th>"
                    + "<th class=\"n\">Attributed</th></tr>\n");
            foreach (var m in r.Metrics)
            {
                var ctrl = m.ControlBefore is Sample cb && m.ControlAfter is Sample ca
                    ? ca.Mean - cb.Mean
                    : (double?)null;

                sb.Append("<tr>");
                sb.Append($"<td>{H(StudyService.Label(m.Metric))}</td>");
                sb.Append($"<td class=\"n\">{(m.Change is Estimate ch ? Signed(ch.Value) : "—")}</td>");
                sb.Append($"<td class=\"n\">{(ctrl is double cv ? Signed(cv) : "—")}</td>");
                sb.Append($"<td class=\"n\"><b>{(m.Adjusted is Estimate ad ? Signed(ad.Value) : "—")}</b></td>");
                sb.Append("</tr>\n");
            }
            sb.Append("</table>\n");
        }

        // --- accuracy ---
        sb.Append("<h2>How accurate the underlying counts are</h2>\n");
        if (p.Accuracy is { Runs: > 0 } a)
        {
            sb.Append($"<p>This site has been validated <b>{a.Runs}</b> time(s) against a hand "
                    + $"count, covering <b>{p.ValidatedHours:N0}</b> hours and "
                    + $"<b>{p.HandCounted:N0}</b> independently counted road users"
                    + (a.LastValidatedUtc is DateTime lv
                        ? $", most recently on {SiteClock.ToLocal(lv):d MMMM yyyy}" : "")
                    + ".</p>\n");

            sb.Append("<table>\n<tr><th>Road user class</th><th class=\"n\">Bias</th>"
                    + "<th class=\"n\">Mean abs. error</th>"
                    + "<th class=\"n\">95% band</th><th class=\"n\">Runs</th></tr>\n");
            foreach (var c in a.Classes)
            {
                sb.Append("<tr>");
                sb.Append($"<td>{H(c.Cls.ToString())}</td>");
                sb.Append($"<td class=\"n\">{(c.Bias * 100).ToString("+0.0;-0.0;0.0", Inv)}%</td>");
                sb.Append($"<td class=\"n\">{(c.Mape * 100).ToString("0.0", Inv)}%</td>");
                sb.Append($"<td class=\"n\">{(c.Ci95 is null ? "not stated" : $"±{(c.Ci95.Value * 100).ToString("0.0", Inv)}%")}</td>");
                sb.Append($"<td class=\"n\">{c.Runs}</td>");
                sb.Append("</tr>\n");
            }
            sb.Append("</table>\n");
            sb.Append($"<p class=\"small muted\">Bias is signed: a positive figure means the "
                    + "system counted more than the observer did. A band is stated only where at "
                    + $"least {AccuracyService.MinRunsForInterval} runs exist for that class; "
                    + "where it says <i>not stated</i>, there were too few checks to put a number "
                    + "on it, which is a different statement from the error being small.</p>\n");

            sb.Append("<h3>The validation runs themselves</h3>\n<table>\n"
                    + "<tr><th>Date</th><th>Method</th><th>Observer</th>"
                    + "<th class=\"n\">Hours</th><th class=\"n\">Hand counted</th></tr>\n");
            foreach (var run in p.ValidationRuns.OrderByDescending(x => x.FromUtc))
            {
                sb.Append("<tr>");
                sb.Append($"<td>{SiteClock.ToLocal(run.FromUtc):d MMM yyyy}</td>");
                sb.Append($"<td class=\"small\">{H(Spaced(run.Method.ToString()))}</td>");
                sb.Append($"<td class=\"small\">{H(run.Observer)}</td>");
                sb.Append($"<td class=\"n\">{(run.ToUtc - run.FromUtc).TotalHours.ToString("N1", Inv)}</td>");
                sb.Append($"<td class=\"n\">{run.GroundTruthTotal:N0}</td>");
                sb.Append("</tr>\n");
            }
            sb.Append("</table>\n");
        }
        else
        {
            sb.Append("<p><b>Not validated.</b> No hand count has been run against this site, so "
                    + "no error band can be stated for any figure above. See the warning at the "
                    + "top of this pack.</p>\n");
        }

        // --- provenance ---
        sb.Append("<h2>What produced these numbers</h2>\n");
        if (p.SiteCameras.Count > 0)
        {
            sb.Append("<table>\n<tr><th>Camera</th><th class=\"n\">Resolution</th>"
                    + "<th class=\"n\">px / m</th><th class=\"n\">fps</th>"
                    + "<th>View</th><th>Rated for</th></tr>\n");
            foreach (var c in p.SiteCameras)
            {
                var ok = c.Verdict.Outputs.Where(o => o.Supported)
                    .Select(o => CameraAssessment.Label(o.Output));
                sb.Append("<tr>");
                sb.Append($"<td><b>{H(c.Camera.Label)}</b><br><span class=\"small muted\">"
                        + $"{H(c.Camera.Location)}</span></td>");
                sb.Append($"<td class=\"n small\">{c.Camera.WidthPx}×{c.Camera.HeightPx}</td>");
                sb.Append($"<td class=\"n\">{c.Camera.PixelsPerMetre.ToString("N1", Inv)}</td>");
                sb.Append($"<td class=\"n\">{c.Camera.Fps.ToString("N0", Inv)}</td>");
                sb.Append($"<td class=\"small\">{H(CameraAssessment.ViewLabel(c.Camera.View))}</td>");
                sb.Append($"<td class=\"small\">{H(string.Join(", ", ok))}</td>");
                sb.Append("</tr>\n");
            }
            sb.Append("</table>\n");
            sb.Append("<p class=\"small muted\">Ratings come from stated thresholds: 8, 16 and 25 "
                    + "pixels per metre to track a vehicle, separate vehicle types, and separate "
                    + "walking from cycling; 8, 12 and 20 frames per second to follow a road user "
                    + "between frames, produce a speed, and resolve a conflict. A camera is rated "
                    + "against the scene it actually covers, so the same camera can pass at a "
                    + "junction and fail across a corridor.</p>\n");
        }
        else
        {
            sb.Append("<p class=\"muted\">No customer camera is registered against this site; the "
                    + "counts came from Gatevio instrumentation.</p>\n");
        }

        // --- caveats ---
        sb.Append("<h2>What this study cannot tell you</h2>\n<ul>\n");
        foreach (var c in r.Caveats) sb.Append($"<li>{H(c)}</li>\n");
        sb.Append("</ul>\n");

        // --- appendix ---
        sb.Append("<h2>The data behind this</h2>\n");
        sb.Append("<p>The daily series every figure above was computed from is published "
                + "alongside this pack as a CSV file, one row per day per metric, for both "
                + "windows and for the control where there is one. Anyone who wants to check "
                + "the arithmetic has the rows to do it with.</p>\n");
        sb.Append("<p class=\"small muted\">Counting conventions, stated because they change the "
                + "answer: windows are cut on local midnight rather than on UTC instants, so no "
                + "partial day enters a daily series as a whole one. A day on which nothing was "
                + "counted enters a count series as a zero rather than being dropped — for a rare "
                + "event such as a conflict, dropping the quiet days would multiply the mean "
                + "several times over. A day with no speed reading is absent instead, because a "
                + "missing speed is not a speed of zero. Intervals are Welch, which does not "
                + "assume the two windows have equal variance.</p>\n");

        if (r.Metrics.Any(m => m.Metric == StudyMetric.Conflicts))
            sb.Append("<p class=\"small muted\">A conflict here is an interaction with a "
                    + $"post-encroachment time of {SafetyMethod.ConflictPetSeconds:0.#} seconds or "
                    + "less — the gap between one road user leaving a point of potential collision "
                    + "and the next arriving at it. The threshold is stated because post-encroachment "
                    + "time moves by more than half a second on the choice of reference point alone, "
                    + "so a conflict count without one cannot be compared with anybody else's. A "
                    + "conflict is a leading indicator and not a crash: it says whether something "
                    + "moved, months before collision records could, and it is not a prediction of "
                    + "casualties.</p>\n");

        sb.Append($"<footer>Gatevio · {H(p.CustomerName)} · generated "
                + $"{p.GeneratedUtc:yyyy-MM-dd HH:mm} UTC<br>"
                + "This pack records measurements of road users. It contains no licence plates "
                + "and no identification of any individual, and Gatevio is not an enforcement "
                + "system.</footer>\n</body></html>");

        return sb.ToString();

        void Row(string k, string v) =>
            sb.Append($"<tr><td style=\"width:30%\"><b>{H(k)}</b></td><td>{v}</td></tr>\n");
    }

    static string Signed(double v) => v.ToString("+#,##0.0;-#,##0.0;0", Inv);

    /// <summary>ManualVideoReview → "Manual video review", for a reader outside the product.</summary>
    static string Spaced(string pascal)
    {
        var sb = new StringBuilder();
        foreach (var ch in pascal)
        {
            if (char.IsUpper(ch) && sb.Length > 0) sb.Append(' ').Append(char.ToLower(ch));
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Escapes text that came from the database. Site names, study titles and
    /// control rationales are typed by customers, and this file is emailed on to
    /// people who did not type them.
    /// </summary>
    static string H(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;");
}
