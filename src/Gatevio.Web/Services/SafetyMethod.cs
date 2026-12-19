namespace Gatevio.Web.Services;

/// <summary>
/// The method behind every conflict figure this product publishes, and the
/// statistics that stop a ranking of rare events from being a ranking of noise.
///
/// Why this exists at all. The reporting a European city owes under Implementing
/// Regulation (EU) 2026/1554 is drawn from the CARE database, police records and
/// hospital records — that is, from collisions that have already happened. A city
/// trying to halve road deaths by 2030 therefore cannot use its own mandated
/// indicators to find out whether a measure worked: it has to wait for the harm
/// to accumulate first. Surrogate safety measurement answers the question the
/// mandated indicators structurally cannot, which is why it survives as the one
/// genuine demand driver in this market.
///
/// That only holds if the figures are defensible. Post-encroachment time moves by
/// more than half a second on the choice of reference point alone, and no vendor
/// in this sector publishes theirs — so a conflict rate without a stated method is
/// not comparable to anything, including itself a year later.
/// </summary>
public static class SafetyMethod
{
    // --- what counts as a conflict -----------------------------------------

    /// <summary>
    /// Post-encroachment time at or below which an interaction is recorded as a
    /// conflict: the gap between one road user leaving a point of potential
    /// collision and the next arriving at it.
    /// </summary>
    public const double ConflictPetSeconds = 5.0;

    /// <summary>
    /// PET thresholds for the five severity grades, highest severity first.
    /// A grade is a band of PET and nothing else, so two sites graded by this
    /// scale are graded the same way.
    /// </summary>
    public static readonly (int Grade, double MaxPet, string Label)[] SeverityBands =
    [
        (5, 0.8, "Critical"),
        (4, 1.3, "Serious"),
        (3, 1.9, "Moderate"),
        (2, 2.6, "Slight"),
        (1, ConflictPetSeconds, "Marginal")
    ];

    /// <summary>Grade 4 and above. Used for reporting, never for ranking.</summary>
    public const int HighSeverityGrade = 4;

    /// <summary>
    /// Below this many observed conflicts a site is not ranked at all.
    ///
    /// With three events the 95% interval on the rate spans roughly a factor of
    /// five. Placing such a site at a position in an ordered list implies a
    /// precision that is not there, and a city that resurfaces the wrong junction
    /// because of it has been harmed by the product, not helped.
    /// </summary>
    public const int MinEventsToRank = 5;

    public static string SeverityLabel(int grade) =>
        SeverityBands.FirstOrDefault(b => b.Grade == grade).Label ?? grade.ToString();

    // --- rare-event statistics ---------------------------------------------

    /// <summary>A count and the range the underlying rate could plausibly take.</summary>
    public readonly record struct CountInterval(double Low, double High);

    /// <summary>
    /// A 95% interval for a Poisson count, by Byar's approximation.
    ///
    /// Conflicts are rare events in a window of exposure, which is the textbook
    /// Poisson case. Byar's method is the standard approximation for exactly this
    /// use — counts of rare events normalised to a population — and sits within
    /// about one percent of the exact interval for counts of one or more. The
    /// exact method is a chi-square quantile; the difference is far smaller than
    /// anything else in this measurement, and this one can be written out in a
    /// method note that a reader can check by hand.
    ///
    /// For a count of zero there is no lower bound and the upper bound is 3.0,
    /// which is the exact one: observing nothing is consistent with a true rate
    /// of up to three events per window.
    /// </summary>
    public static CountInterval PoissonInterval95(int k)
    {
        if (k <= 0) return new(0, 2.9957);

        const double z = 1.959964;
        double lo = k * Math.Pow(1 - 1.0 / (9 * k) - z / (3 * Math.Sqrt(k)), 3);
        double hi = (k + 1) * Math.Pow(1 - 1.0 / (9 * (k + 1)) + z / (3 * Math.Sqrt(k + 1)), 3);
        return new(Math.Max(0, lo), hi);
    }

    /// <summary>How a site compares with the network it belongs to.</summary>
    public enum Standing { Above, Typical, Below, NotRanked }

    public record SiteStanding(
        double Rate,          // conflicts per 100k road users
        double RateLow,
        double RateHigh,
        double Expected,      // conflicts the network rate predicts for this exposure
        double Ratio,         // observed / expected
        double RatioLow,
        double RatioHigh,
        Standing Standing,
        /// <summary>
        /// Conflicts that would have to be observed, at the rate seen so far,
        /// before this site could be separated from the network. Zero when it
        /// already is, or when the rate is so close to parity that no practical
        /// amount of watching would settle it.
        /// </summary>
        int EventsNeeded);

    /// <summary>
    /// Turns "we cannot tell" into "here is what would tell us".
    ///
    /// A site reported as not distinguishable is a dead end for an engineer
    /// unless the product also says what it would take. At the ratio observed so
    /// far, this is the count at which the interval would stop straddling
    /// parity — which converts directly into how much longer the site has to be
    /// watched, and therefore into a decision about whether it is worth watching.
    ///
    /// Capped: beyond a few hundred events the honest answer is that a site this
    /// close to the network rate will not be separated by waiting, and should be
    /// judged on something other than its conflict count.
    /// </summary>
    public static int EventsToSeparate(double ratio)
    {
        if (ratio <= 0 || Math.Abs(ratio - 1) < 0.02) return 0;

        for (int k = MinEventsToRank; k <= 400; k++)
        {
            var ci = PoissonInterval95(k);
            double expectedAtK = k / ratio;
            if (ratio > 1 ? ci.Low > expectedAtK : ci.High < expectedAtK) return k;
        }
        return 0;
    }

    /// <summary>
    /// Compares one site's observed conflicts against what the whole network's
    /// rate predicts for that site's exposure.
    ///
    /// Ranking by rate alone answers "which site has the highest number", which
    /// at these counts is often answered by chance. The question a highway
    /// authority is actually asking is "is this site worse than our roads
    /// generally, by more than the counting noise", and that is a comparison of
    /// observed against expected with an interval attached. A site is called out
    /// only when the whole interval sits on one side of parity.
    /// </summary>
    public static SiteStanding Compare(int observed, long exposure, double networkRatePer100k)
    {
        double per100k = exposure / 100_000.0;
        double rate = per100k > 0 ? observed / per100k : 0;

        var ci = PoissonInterval95(observed);
        double rateLow = per100k > 0 ? ci.Low / per100k : 0;
        double rateHigh = per100k > 0 ? ci.High / per100k : 0;

        double expected = networkRatePer100k * per100k;
        double ratio = expected > 0 ? observed / expected : 0;
        double ratioLow = expected > 0 ? ci.Low / expected : 0;
        double ratioHigh = expected > 0 ? ci.High / expected : 0;

        var standing =
            observed < MinEventsToRank || exposure == 0 || expected <= 0 ? Standing.NotRanked
            : ratioLow > 1 ? Standing.Above
            : ratioHigh < 1 ? Standing.Below
            : Standing.Typical;

        var needed = standing is Standing.Above or Standing.Below ? 0 : EventsToSeparate(ratio);

        return new(rate, rateLow, rateHigh, expected, ratio, ratioLow, ratioHigh, standing, needed);
    }

    public static string StandingLabel(Standing s) => s switch
    {
        Standing.Above => "Above network rate",
        Standing.Below => "Below network rate",
        Standing.Typical => "Not distinguishable",
        _ => "Too few to rank"
    };
}
