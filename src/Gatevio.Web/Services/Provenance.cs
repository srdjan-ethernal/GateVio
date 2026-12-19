using Gatevio.Web.Data;

namespace Gatevio.Web.Services;

/// <summary>
/// A machine-readable reason not to trust a figure at face value.
///
/// The code is the point. Prose in a documentation page is read once by a
/// developer and never again by the pipeline; a code can be branched on, so a
/// publishing job can refuse to put a confounded figure on a council's open data
/// portal without anyone having to remember.
/// </summary>
public record Caveat(string Code, string Detail);

public record ApiProvenance(
    object? Model,
    object? Accuracy,
    object? Coverage,
    List<Caveat> Caveats)
{
    public bool Safe => Caveats.Count == 0;
}

/// <summary>
/// Carries the product's own doubts across the API boundary.
///
/// Every page in this application states what its numbers are worth: the error
/// band, the model that produced them, whether a comparison straddles a retrain.
/// None of that reached an API customer. The accuracy endpoint existed, but as a
/// separate call nobody joins — so in practice the figures and their uncertainty
/// travelled apart, which means they travelled alone.
///
/// That is worse than having neither. A city pulling counts into its own
/// reporting tool republishes them as settled fact, under its own name, with the
/// caveats stripped off somewhere this product cannot see. The honesty has to
/// ride on the same response as the number, or it does not exist.
/// </summary>
public class Provenance(ModelRegistry models, AccuracyService accuracy, Coverage coverage)
{
    public const string NeverValidated = "never_validated";
    public const string NotMeasuredOnRunningModel = "accuracy_not_measured_on_running_model";
    public const string TooFewRuns = "too_few_runs_for_band";
    public const string ModelChangedInWindow = "model_changed_in_window";
    public const string IncompleteCoverage = "incomplete_coverage";
    public const string CurrentlyDown = "site_currently_down";

    public async Task<ApiProvenance> ForAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        var caveats = new List<Caveat>();

        var sm = await models.ForSiteAsync(siteId);
        var acc = await accuracy.GetSiteAccuracyAsync(siteId);

        // Before anything else: a total computed over a window the site did not
        // fully measure is low by an unknown amount, and nothing downstream can
        // recover it. This is the one caveat here that makes a number wrong
        // rather than uncertain.
        var cov = await coverage.ForWindowAsync(siteId, fromUtc, toUtc);

        if (!cov.Complete)
        {
            var causes = string.Join(", ", cov.Outages
                .Select(o => Coverage.Describe(o.Cause).ToLowerInvariant()).Distinct());

            caveats.Add(new(IncompleteCoverage,
                $"The site measured {cov.Fraction:P1} of this window. {cov.DaysDropped} day(s) "
              + $"fell below {Coverage.MinUsableDay:P0} coverage ({causes}). Totals over this "
              + "range are low by an amount this data cannot recover, and the shortfall is "
              + "indistinguishable from traffic that went away. Use the per-day breakdown and "
              + "drop the affected days, or request a window that excludes them."));
        }

        if (cov.Outages.Any(o => o.ToUtc == null))
        {
            caveats.Add(new(CurrentlyDown,
                "The site is not reporting as of this response. Figures that include the "
              + "present will keep falling short until it is back, so a scheduled pull will "
              + "show a decline that is an outage, not a trend."));
        }

        object? model = sm?.Current is ModelVersion mv
            ? new
            {
                name = mv.Name,
                purpose = mv.Purpose,
                licence = mv.Licence,
                licenceStanding = mv.Standing.ToString(),
                runningSince = sm!.Since
            }
            : null;

        // A figure computed across a retrain is partly a figure about the
        // retrain. The consumer cannot see this from the numbers, and by the
        // time it reaches a committee paper nobody can.
        var changes = await models.ChangesInWindowAsync(siteId, fromUtc, toUtc);
        foreach (var c in changes)
        {
            caveats.Add(new(ModelChangedInWindow,
                $"The detector changed from {c.From.Name} to {c.To.Name} on "
              + $"{c.AtUtc:yyyy-MM-dd}, inside the window requested. Figures spanning this "
              + "date mix two instruments: any difference across it is partly the new model "
              + "and this data cannot separate the two. Request each side separately, or "
              + "treat a comparison across it as indicative only."));
        }

        object? accuracyBlock = null;

        if (acc is null || acc.Runs == 0)
        {
            caveats.Add(new(NeverValidated,
                "This site has never been checked against a hand count. The counts are what "
              + "the system measured, with no independent evidence of how close that is to "
              + "what passed."));
        }
        else if (sm?.AccuracyStale == true)
        {
            // Deliberately withheld rather than attached with a note. A band in
            // the payload gets used; a note beside it does not.
            caveats.Add(new(NotMeasuredOnRunningModel,
                $"The {acc.Runs} validation run(s) at this site measured an earlier model "
              + $"version, not {sm.Current?.Name ?? "the one running"}. No error band is "
              + "published for the current configuration, because carrying the old one "
              + "across a retrain would make it a claim rather than a measurement."));
        }
        else
        {
            var bands = acc.Classes
                .Where(c => c.Sufficient && c.Ci95 is not null)
                .ToDictionary(c => c.Cls.ToString(), c => new
                {
                    runs = c.Runs,
                    biasPct = Math.Round(c.Bias * 100, 2),
                    mapePct = Math.Round(c.Mape * 100, 2),
                    band95Pct = Math.Round(c.Ci95!.Value * 100, 2)
                });

            accuracyBlock = new
            {
                runs = acc.Runs,
                lastValidatedUtc = acc.LastValidatedUtc,
                measuredOnModel = sm?.Current?.Name,
                classes = bands
            };

            if (acc.Runs < AccuracyService.MinRunsForInterval)
            {
                caveats.Add(new(TooFewRuns,
                    $"Validated {acc.Runs} time(s). An error band needs at least "
                  + $"{AccuracyService.MinRunsForInterval} independent runs before it means "
                  + "anything, so none is published for the classes below that threshold."));
            }
        }

        var coverageBlock = new
        {
            fraction = Math.Round(cov.Fraction, 4),
            daysInWindow = cov.DaysInWindow,
            daysUsable = cov.DaysUsable,
            minUsableDayFraction = Coverage.MinUsableDay,
            outages = cov.Outages.Select(o => new
            {
                fromUtc = o.FromUtc,
                toUtc = o.ToUtc,
                cause = o.Cause.ToString(),
                note = o.Note
            })
        };

        return new ApiProvenance(model, accuracyBlock, coverageBlock, caveats);
    }
}
