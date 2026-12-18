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
}
