namespace Gatevio.Web.Services;

/// <summary>One group of daily observations, reduced to what the tests need.</summary>
public readonly record struct Sample(int N, double Mean, double Variance)
{
    /// <summary>Squared standard error of the mean — the quantity that adds across groups.</summary>
    public double SeSquared => N > 0 ? Variance / N : 0;

    public static Sample From(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return new Sample(0, 0, 0);
        var mean = values.Average();
        // Sample variance (n-1). With one observation there is no spread to
        // measure, which correctly yields an infinite-width interval later.
        var v = values.Count > 1
            ? values.Sum(x => (x - mean) * (x - mean)) / (values.Count - 1)
            : 0;
        return new Sample(values.Count, mean, v);
    }
}

/// <summary>
/// An estimated difference with the interval around it, and whether that
/// interval clears zero.
/// </summary>
public readonly record struct Estimate(
    double Value, double Low, double High, double Df, bool Significant)
{
    public bool Increase => Significant && Value > 0;
    public bool Decrease => Significant && Value < 0;
}

/// <summary>
/// The small amount of statistics a before/after study needs, kept in one place
/// so the assumptions are visible rather than scattered through the pages.
///
/// Welch rather than Student throughout: the two windows are different stretches
/// of calendar time and there is no reason to assume equal variance — a road
/// diet can change how variable the traffic is as well as how much of it there is.
/// </summary>
public static class Stats
{
    /// <summary>
    /// Welch–Satterthwaite effective degrees of freedom for a linear combination
    /// of group means. Generalised to any number of groups so the same routine
    /// serves both a two-window comparison and a four-group difference-in-differences.
    /// </summary>
    public static double WelchDf(params Sample[] groups)
    {
        var usable = groups.Where(g => g.N > 1).ToArray();
        if (usable.Length == 0) return 0;

        var num = usable.Sum(g => g.SeSquared);
        var den = usable.Sum(g => g.SeSquared * g.SeSquared / (g.N - 1));
        return den > 0 ? num * num / den : 0;
    }

    /// <summary>
    /// Two-sided 97.5% quantile of Student's t, by the Cornish–Fisher expansion.
    ///
    /// An approximation, not a table lookup: within about 0.001 of the exact
    /// value for df of 10 or more, which is well inside the precision this
    /// product reports. Below df 3 it is not used, because an interval built on
    /// two or three daily observations would be a decoration rather than a result.
    /// </summary>
    public static double TCritical95(double df)
    {
        if (df < 3) return double.NaN;
        const double z = 1.959963985;
        var g1 = (z * z * z + z) / 4;
        var g2 = (5 * Math.Pow(z, 5) + 16 * z * z * z + 3 * z) / 96;
        var g3 = (3 * Math.Pow(z, 7) + 19 * Math.Pow(z, 5) + 17 * z * z * z - 15 * z) / 384;
        return z + g1 / df + g2 / (df * df) + g3 / (df * df * df);
    }

    /// <summary>
    /// The difference between two groups' means, with a Welch 95% interval.
    /// Returns null when there are too few observations to say anything.
    /// </summary>
    public static Estimate? Difference(Sample after, Sample before)
    {
        if (after.N < 2 || before.N < 2) return null;

        var diff = after.Mean - before.Mean;
        var se = Math.Sqrt(after.SeSquared + before.SeSquared);
        var df = WelchDf(after, before);
        var t = TCritical95(df);
        if (double.IsNaN(t) || se <= 0) return null;

        var half = t * se;
        return new Estimate(diff, diff - half, diff + half, df,
            Significant: (diff - half) * (diff + half) > 0);
    }

    /// <summary>
    /// Difference-in-differences: what changed at the treated site over and above
    /// what changed at the control over the same weeks.
    ///
    /// This is the number that survives a sceptical reader. A plain before/after
    /// credits the intervention with the weather, the season, the fuel price and
    /// every other thing that moved in those weeks; subtracting an untreated site
    /// that lived through the same weeks removes all of it that is shared.
    ///
    /// What it does NOT remove is anything that hit one site and not the other —
    /// a diversion, roadworks nearby, a new shop. The control is an argument, not
    /// a proof, which is why the study records why it was chosen.
    /// </summary>
    public static Estimate? DifferenceInDifferences(
        Sample treatedAfter, Sample treatedBefore,
        Sample controlAfter, Sample controlBefore)
    {
        if (treatedAfter.N < 2 || treatedBefore.N < 2 ||
            controlAfter.N < 2 || controlBefore.N < 2) return null;

        var did = (treatedAfter.Mean - treatedBefore.Mean)
                - (controlAfter.Mean - controlBefore.Mean);

        var se = Math.Sqrt(treatedAfter.SeSquared + treatedBefore.SeSquared
                         + controlAfter.SeSquared + controlBefore.SeSquared);
        var df = WelchDf(treatedAfter, treatedBefore, controlAfter, controlBefore);
        var t = TCritical95(df);
        if (double.IsNaN(t) || se <= 0) return null;

        var half = t * se;
        return new Estimate(did, did - half, did + half, df,
            Significant: (did - half) * (did + half) > 0);
    }

    // --- screening many sites at once --------------------------------------

    /// <summary>
    /// Two-sided p for the difference of two means, Welch again.
    ///
    /// A confidence interval answers "how big" and is the right thing to publish
    /// about one result. Screening dozens of sites at once asks a different
    /// question — which of these is worth looking at — and that needs a p, so the
    /// whole set can be corrected together.
    /// </summary>
    public static double? PValue(Sample after, Sample before)
    {
        if (after.N < 2 || before.N < 2) return null;

        var se = Math.Sqrt(after.SeSquared + before.SeSquared);
        if (se <= 0) return null;

        var t = Math.Abs(after.Mean - before.Mean) / se;
        var df = WelchDf(after, before);
        if (double.IsNaN(df) || df <= 0) return null;

        // Two-sided: P(|T| > t) = I_{df/(df+t²)}(df/2, 1/2).
        return RegularisedBeta(df / (df + t * t), df / 2.0, 0.5);
    }

    /// <summary>
    /// Benjamini–Hochberg. Returns the largest p that survives, or null if none
    /// does; every test with p at or below it is a finding.
    ///
    /// The reason this is here rather than a plain 5% test on each site: with
    /// eleven sites and six metrics there are sixty-six tests, and at 5% each you
    /// expect three findings every single run from nothing but noise. A product
    /// that cries wolf three times a week is one the customer stops opening,
    /// which costs more than missing a real change would.
    ///
    /// Controlling the false discovery rate rather than the family-wise error is
    /// the deliberate choice. Bonferroni would hold the chance of any false alarm
    /// below 5% and in exchange would miss nearly everything real; this is a
    /// screening tool, and q = 0.10 means about one in ten of the sites it raises
    /// will be noise — stated plainly, because the engineer who walks out to look
    /// deserves to know the rate.
    /// </summary>
    public static double? BenjaminiHochbergThreshold(IReadOnlyList<double> pValues, double q)
    {
        if (pValues.Count == 0) return null;

        var sorted = pValues.OrderBy(p => p).ToList();
        double? threshold = null;

        for (int i = 0; i < sorted.Count; i++)
        {
            // Rank is 1-based; a test survives if p ≤ (rank / m) · q.
            if (sorted[i] <= (i + 1.0) / sorted.Count * q) threshold = sorted[i];
        }

        return threshold;
    }

    /// <summary>
    /// Regularised incomplete beta I_x(a, b), by the Lentz continued fraction.
    ///
    /// Written out rather than pulled in because it is the only thing standing
    /// between a t statistic and a p value, and a statistics page that cannot
    /// explain where its own numbers come from has no business lecturing anyone
    /// about method.
    /// </summary>
    static double RegularisedBeta(double x, double a, double b)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;

        var lbeta = LogGamma(a + b) - LogGamma(a) - LogGamma(b);
        var front = Math.Exp(lbeta + a * Math.Log(x) + b * Math.Log(1 - x));

        // The fraction converges quickly only for x < (a+1)/(a+b+2); use the
        // symmetry I_x(a,b) = 1 − I_{1−x}(b,a) otherwise.
        if (x > (a + 1) / (a + b + 2))
            return 1 - RegularisedBeta(1 - x, b, a);

        const double tiny = 1e-30;
        double f = 1, c = 1, d = 0;

        for (int i = 0; i <= 300; i++)
        {
            int m = i / 2;
            double numerator =
                i == 0 ? 1
              : i % 2 == 0 ? m * (b - m) * x / ((a + 2.0 * m - 1) * (a + 2.0 * m))
              : -((a + m) * (a + b + m) * x) / ((a + 2.0 * m) * (a + 2.0 * m + 1));

            d = 1 + numerator * d;
            if (Math.Abs(d) < tiny) d = tiny;
            d = 1 / d;

            c = 1 + numerator / c;
            if (Math.Abs(c) < tiny) c = tiny;

            var delta = c * d;
            f *= delta;

            if (Math.Abs(1 - delta) < 1e-12) break;
        }

        return front * (f - 1) / a;
    }

    /// <summary>Lanczos approximation, good to about fifteen digits.</summary>
    static double LogGamma(double z)
    {
        double[] g =
        [
            676.5203681218851, -1259.1392167224028, 771.32342877765313,
            -176.61502916214059, 12.507343278686905, -0.13857109526572012,
            9.9843695780195716e-6, 1.5056327351493116e-7
        ];

        if (z < 0.5)
            return Math.Log(Math.PI / Math.Sin(Math.PI * z)) - LogGamma(1 - z);

        z -= 1;
        double x = 0.99999999999980993;
        for (int i = 0; i < g.Length; i++) x += g[i] / (z + i + 1);

        var t = z + g.Length - 0.5;
        return 0.5 * Math.Log(2 * Math.PI) + (z + 0.5) * Math.Log(t) - t + Math.Log(x);
    }
}
